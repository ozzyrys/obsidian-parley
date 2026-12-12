import { afterEach, describe, expect, it, vi } from "vitest";
import {
  ParleyEventSocket,
  parseDomainEventEnvelope,
} from "../src/daemon/events";
import {
  ParleyPtySocket,
  PtyReconnectPolicy,
  PTY_RECONNECT_MAX_ATTEMPTS,
  ptyReconnectDelayMs,
  type WebSocketLike,
} from "../src/daemon/ptySocket";
import type { DomainEventEnvelopeDto } from "../src/protocol";

class FakeWebSocket implements WebSocketLike {
  binaryType: BinaryType = "arraybuffer";
  readyState = 0;
  onopen: ((ev: Event) => unknown) | null = null;
  onmessage: ((ev: MessageEvent) => unknown) | null = null;
  onerror: ((ev: Event) => unknown) | null = null;
  onclose: ((ev: CloseEvent) => unknown) | null = null;

  constructor(readonly url: string) {}

  open(): void {
    this.readyState = 1;
    this.onopen?.(new Event("open"));
  }

  receive(text: string): void {
    this.onmessage?.({ data: text } as MessageEvent);
  }

  send(): void {}

  close(code = 1000, reason = ""): void {
    this.readyState = 3;
    this.onclose?.({ code, reason, wasClean: true } as CloseEvent);
  }
}

function envelope(
  seq: number,
  event: string,
  overrides: Partial<DomainEventEnvelopeDto> = {},
): string {
  return JSON.stringify({
    seq,
    timestamp_utc: "2026-12-12T00:00:00Z",
    vault_id: "v_test",
    event,
    file_path: null,
    thread_id: null,
    batch_id: null,
    payload: null,
    ...overrides,
  });
}

interface SocketHarness {
  socket: ParleyEventSocket;
  sockets: FakeWebSocket[];
  urls: string[];
  events: DomainEventEnvelopeDto[];
  gaps: number[];
  escalations: number[];
  errors: unknown[];
  instanceIds: string[];
  cursors: number[];
}

function makeSocket(
  overrides: {
    initialSinceSeq?: number | null;
    initialInstanceId?: string | null;
    expectedVaultId?: string;
  } = {},
): SocketHarness {
  const sockets: FakeWebSocket[] = [];
  const urls: string[] = [];
  const events: DomainEventEnvelopeDto[] = [];
  const gaps: number[] = [];
  const escalations: number[] = [];
  const errors: unknown[] = [];
  const instanceIds: string[] = [];
  const cursors: number[] = [];

  const socket = new ParleyEventSocket({
    initialSinceSeq: overrides.initialSinceSeq ?? null,
    initialInstanceId: overrides.initialInstanceId ?? null,
    expectedVaultId: overrides.expectedVaultId,
    reconnectBaseDelayMs: 10,
    reconnectMaxDelayMs: 40,
    buildUrl: (sinceSeq) => {
      const url = `ws://events?since=${sinceSeq ?? "null"}`;
      urls.push(url);
      return url;
    },
    getProtocols: () => [],
    webSocketFactory: (url) => {
      const ws = new FakeWebSocket(url);
      sockets.push(ws);
      return ws;
    },
    onEvent: (env) => events.push(env),
    onSeqGap: (seq) => gaps.push(seq),
    onReconnectEscalate: (n) => escalations.push(n),
    onError: (err) => errors.push(err),
    onInstanceId: (id) => instanceIds.push(id),
    onCursorChange: (seq) => cursors.push(seq),
  });

  return { socket, sockets, urls, events, gaps, escalations, errors, instanceIds, cursors };
}

describe("parseDomainEventEnvelope validation (MIN-PLG-6)", () => {
  it("rejects non-safe-integer, negative, and fractional seq values", () => {
    expect(() => parseDomainEventEnvelope(envelope(Number.POSITIVE_INFINITY, "thread.updated"))).toThrow();
    expect(() => parseDomainEventEnvelope(envelope(1e999, "thread.updated"))).toThrow();
    expect(() => parseDomainEventEnvelope(envelope(-1, "thread.updated"))).toThrow();
    expect(() => parseDomainEventEnvelope(envelope(1.5, "thread.updated"))).toThrow();
    expect(() => parseDomainEventEnvelope(envelope(Number.NaN, "thread.updated"))).toThrow();
  });

  it("rejects a missing or empty vault_id and a non-string event", () => {
    expect(() =>
      parseDomainEventEnvelope(
        JSON.stringify({ seq: 1, timestamp_utc: "", vault_id: "", event: "thread.updated" }),
      ),
    ).toThrow();
    expect(() =>
      parseDomainEventEnvelope(JSON.stringify({ seq: 1, timestamp_utc: "", event: "thread.updated" })),
    ).toThrow();
    expect(() =>
      parseDomainEventEnvelope(JSON.stringify({ seq: 1, timestamp_utc: "", vault_id: "v", event: 7 })),
    ).toThrow();
  });

  it("parses a well-formed envelope", () => {
    const parsed = parseDomainEventEnvelope(
      envelope(7, "thread.updated", { thread_id: "thr_a", file_path: "notes/a.md" }),
    );
    expect(parsed.seq).toBe(7);
    expect(parsed.vault_id).toBe("v_test");
    expect(parsed.event).toBe("thread.updated");
    expect(parsed.thread_id).toBe("thr_a");
    expect(parsed.file_path).toBe("notes/a.md");
  });
});

describe("event socket stream integrity (BUG-13 / MIN-PLG-2 / MIN-PLG-6)", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it("routes malformed frames to onError without advancing the cursor", () => {
    const h = makeSocket({ initialSinceSeq: 5 });
    h.socket.start();
    const ws = h.sockets[0]!;
    ws.open();

    ws.receive("{not json");
    expect(h.errors).toHaveLength(1);
    expect(h.socket.currentSeq).toBe(5);
    expect(h.events).toHaveLength(0);

    ws.receive(envelope(6, "thread.updated"));
    expect(h.events).toHaveLength(1);
    expect(h.socket.currentSeq).toBe(6);
  });

  it("rejects wrong-vault envelopes without dispatching or advancing the cursor", () => {
    const h = makeSocket({ initialSinceSeq: 5, expectedVaultId: "v_test" });
    h.socket.start();
    const ws = h.sockets[0]!;
    ws.open();

    ws.receive(envelope(9, "thread.updated", { vault_id: "v_other" }));
    expect(h.errors).toHaveLength(1);
    expect(h.events).toHaveLength(0);
    expect(h.socket.currentSeq).toBe(5);
  });

  it("advances the cursor on a seq gap and reports it once", () => {
    const h = makeSocket({ initialSinceSeq: 5 });
    h.socket.start();
    const ws = h.sockets[0]!;
    ws.open();

    ws.receive(envelope(8, "thread.updated"));
    expect(h.events.map((e) => e.seq)).toEqual([8]);
    expect(h.socket.currentSeq).toBe(8);
    expect(h.gaps).toEqual([8]);

    ws.receive(envelope(9, "thread.updated"));
    expect(h.gaps).toEqual([8]);

    // Duplicate/regressed frames stay deduped.
    ws.receive(envelope(7, "thread.updated"));
    expect(h.events.map((e) => e.seq)).toEqual([8, 9]);
  });

  it("resets the cursor and rebuilds the socket when the hello instance_id changes", () => {
    const h = makeSocket({ initialSinceSeq: 50, initialInstanceId: "inst_old" });
    h.socket.start();
    const first = h.sockets[0]!;
    first.open();

    // The restarted daemon's hello carries a new instance_id and a ring seq
    // already past the stale cursor — the classic MIN-PLG-1 hole.
    first.receive(envelope(60, "hello", { payload: { instance_id: "inst_new" } }));
    expect(h.instanceIds).toEqual(["inst_new"]);
    expect(h.cursors).toEqual([0]);
    expect(h.socket.currentSeq).toBe(0);
    // Socket rebuilt against the fresh ring start, not the stale cursor.
    expect(h.sockets).toHaveLength(2);
    expect(h.urls[1]).toBe("ws://events?since=0");

    const second = h.sockets[1]!;
    second.open();
    // Same instance_id on the new socket: no further reset.
    second.receive(envelope(60, "hello", { payload: { instance_id: "inst_new" } }));
    expect(h.sockets).toHaveLength(2);
    expect(h.socket.currentSeq).toBe(0);

    // Ring events now advance from the reset cursor; a jump reports a gap.
    second.receive(envelope(1, "thread.updated"));
    expect(h.socket.currentSeq).toBe(1);
    expect(h.gaps).toHaveLength(0);
    second.receive(envelope(4, "thread.updated"));
    expect(h.gaps).toEqual([4]);
  });

  it("falls back to seq-regression detection when hello carries no instance_id", () => {
    const h = makeSocket({ initialSinceSeq: 50, initialInstanceId: "inst_old" });
    h.socket.start();
    const ws = h.sockets[0]!;
    ws.open();

    // Daemon without instance_id in hello: a regressed ring seq still resets.
    ws.receive(envelope(3, "hello", { payload: {} }));
    expect(h.cursors).toEqual([0]);
    expect(h.sockets).toHaveLength(2);
  });

  it("escalates after three consecutive reconnect failures and resets on success", async () => {
    vi.useFakeTimers();
    const h = makeSocket();
    h.socket.start();

    // Failure 1.
    h.sockets[0]!.open();
    h.sockets[0]!.close(1006, "policy");
    expect(h.escalations).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(10);
    expect(h.sockets).toHaveLength(2);

    // Failure 2.
    h.sockets[1]!.close(1006, "policy");
    await vi.advanceTimersByTimeAsync(20);
    expect(h.sockets).toHaveLength(3);
    expect(h.escalations).toHaveLength(0);

    // Failure 3 → escalate once.
    h.sockets[2]!.close(1006, "policy");
    expect(h.escalations).toEqual([3]);
    await vi.advanceTimersByTimeAsync(40);
    expect(h.sockets).toHaveLength(4);

    // A successful open resets the failure budget.
    h.sockets[3]!.open();
    h.sockets[3]!.close(1006, "policy");
    await vi.advanceTimersByTimeAsync(10);
    h.sockets[4]!.close(1006, "policy");
    expect(h.escalations).toEqual([3]);
  });

  it("stops reconnecting after stop()", async () => {
    vi.useFakeTimers();
    const h = makeSocket();
    h.socket.start();
    h.sockets[0]!.close(1006, "policy");
    h.socket.stop();
    await vi.advanceTimersByTimeAsync(100);
    expect(h.sockets).toHaveLength(1);
  });
});

describe("PTY stream reconnect policy (slice-3 follow-up)", () => {
  it("backs off exponentially, caps at the max, and exhausts to null", () => {
    expect(ptyReconnectDelayMs(0)).toBe(500);
    expect(ptyReconnectDelayMs(1)).toBe(1000);
    expect(ptyReconnectDelayMs(2)).toBe(2000);
    expect(ptyReconnectDelayMs(3)).toBe(4000);
    expect(ptyReconnectDelayMs(4)).toBe(8000);
    expect(ptyReconnectDelayMs(PTY_RECONNECT_MAX_ATTEMPTS)).toBeNull();
    expect(ptyReconnectDelayMs(99)).toBeNull();
  });

  it("surfaces a server-side close to handlers.onClose (the XtermPane reconnect hook)", () => {
    let captured: FakeWebSocket | null = null;
    const closed: Array<{ code: number; reason: string }> = [];
    const socket = new ParleyPtySocket({
      url: "ws://pty?replay=true",
      protocols: [],
      webSocketFactory: (url) => {
        captured = new FakeWebSocket(url);
        return captured;
      },
      handlers: {
        onOutput: () => {},
        onClose: (ev) => closed.push({ code: ev.code, reason: ev.reason }),
      },
    });

    socket.connect();
    captured!.open();
    captured!.close(1006, "slow-client policy");

    expect(closed).toEqual([{ code: 1006, reason: "slow-client policy" }]);
  });
});

describe("PTY pane reconnect exit gate (slice-6 P0)", () => {
  it("does not schedule a reconnect when the socket closes on an already-exited session", () => {
    // Normal shell exit: the server sends replay_end + exited, THEN closes the
    // socket. replay_end resets the attempt budget BEFORE onClose runs, so
    // without the exit gate the close would reconnect forever on every exited
    // tab (replay → exited → close → replay …).
    const policy = new PtyReconnectPolicy();
    policy.markReplayEnd();
    policy.markExited();
    expect(policy.onClose()).toEqual({ kind: "skip" });
    // Repeated closes (e.g. reconnect attempts that hit the exited session) stay skipped.
    expect(policy.onClose()).toEqual({ kind: "skip" });
  });

  it("skips the reconnect even when the exit frame arrives without a prior replay_end", () => {
    const policy = new PtyReconnectPolicy();
    policy.markExited();
    expect(policy.onClose()).toEqual({ kind: "skip" });
  });

  it("still schedules bounded reconnects for live-session drops and exhausts", () => {
    const policy = new PtyReconnectPolicy();
    const outcomes = Array.from(
      { length: PTY_RECONNECT_MAX_ATTEMPTS + 1 },
      () => policy.onClose(),
    );
    expect(outcomes.map((outcome) => outcome.kind)).toEqual([
      "retry",
      "retry",
      "retry",
      "retry",
      "retry",
      "exhausted",
    ]);
    expect(outcomes[0]).toEqual({ kind: "retry", delayMs: 500, attempt: 1 });
    expect(outcomes[4]).toEqual({ kind: "retry", delayMs: 8000, attempt: 5 });
  });

  it("restarts the attempt budget after a successful replay of a live session", () => {
    const policy = new PtyReconnectPolicy();
    expect(policy.onClose()).toEqual({ kind: "retry", delayMs: 500, attempt: 1 });
    policy.markReplayEnd();
    expect(policy.onClose()).toEqual({ kind: "retry", delayMs: 500, attempt: 1 });
  });
});