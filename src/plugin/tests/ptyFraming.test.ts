import { describe, expect, it, vi } from "vitest";
import { ParleyEventSocket, parseDomainEventEnvelope, parsePtySessionChangedPayload } from "../src/daemon/events";
import {
  PTY_ACK_WATERMARK_BYTES,
  PTY_FRAME_CONTROL,
  PTY_FRAME_RAW,
  ParleyPtySocket,
  PtyAckTracker,
  decodePtyFrame,
  encodePtyAckFrame,
  encodePtyControlFrame,
  encodePtyRawFrame,
  encodePtyResizeFrame,
  encodePtySignalFrame,
  type WebSocketLike,
} from "../src/daemon/ptySocket";
import type { PtySessionInfoDto } from "../src/protocol";
import { BUILTIN_AGENT_PRESETS, mergeParleySettings } from "../src/settingsModel";
import { createParleyStore } from "../src/state/store";

class FakeWebSocket implements WebSocketLike {
  binaryType: BinaryType = "arraybuffer";
  readyState = 0;
  onopen: ((ev: Event) => unknown) | null = null;
  onmessage: ((ev: MessageEvent) => unknown) | null = null;
  onerror: ((ev: Event) => unknown) | null = null;
  onclose: ((ev: CloseEvent) => unknown) | null = null;

  readonly sentFrames: Uint8Array[] = [];
  readonly url: string;
  readonly protocols: string[];
  closedWith: { code?: number; reason?: string } | null = null;

  constructor(url: string, protocols: string[]) {
    this.url = url;
    this.protocols = protocols;
  }

  open(): void {
    this.readyState = 1;
    this.onopen?.(new Event("open"));
  }

  receiveBinary(frame: Uint8Array): void {
    const copy = frame.slice().buffer;
    this.onmessage?.({ data: copy } as MessageEvent);
  }

  receiveText(text: string): void {
    this.onmessage?.({ data: text } as MessageEvent);
  }

  send(data: string | ArrayBufferLike | Blob | ArrayBufferView): void {
    if (data instanceof Uint8Array) {
      this.sentFrames.push(data.slice());
    } else if (ArrayBuffer.isView(data)) {
      this.sentFrames.push(new Uint8Array(data.buffer, data.byteOffset, data.byteLength).slice());
    } else if (data instanceof ArrayBuffer) {
      this.sentFrames.push(new Uint8Array(data).slice());
    }
  }

  close(code?: number, reason?: string): void {
    this.readyState = 3;
    this.closedWith = { code, reason };
    this.onclose?.({
      code: code ?? 1000,
      reason: reason ?? "",
      wasClean: true,
    } as CloseEvent);
  }
}

function makeSession(overrides: Partial<PtySessionInfoDto> & { session_id: string }): PtySessionInfoDto {
  return {
    session_id: overrides.session_id,
    vault_id: overrides.vault_id ?? "v_test123",
    label: overrides.label ?? "PowerShell / Shell",
    working_directory: overrides.working_directory ?? "C:/vault",
    columns: overrides.columns ?? 120,
    rows: overrides.rows ?? 32,
    is_running: overrides.is_running ?? true,
    exit_code: overrides.exit_code ?? null,
    created_at_utc: overrides.created_at_utc ?? "2026-11-11T10:00:00.000Z",
    last_output_utc: overrides.last_output_utc ?? null,
  };
}

describe("PTY binary frame codec (0x00 raw + 0x01 JSON control)", () => {
  it("round-trips 0x00 raw UTF-8 and arbitrary binary bytes", () => {
    const ansiChunk = "\x1b[32momp>\x1b[0m hello 🚀\r\n";
    const encoded = encodePtyRawFrame(ansiChunk);
    expect(encoded[0]).toBe(PTY_FRAME_RAW);

    const decoded = decodePtyFrame(encoded.buffer);
    expect(decoded.kind).toBe("raw");
    if (decoded.kind === "raw") {
      expect(new TextDecoder().decode(decoded.data)).toBe(ansiChunk);
    }

    const rawBytes = new Uint8Array([0x00, 0xff, 0x1b, 0x5b, 0x32, 0x4a]);
    const encodedBinary = encodePtyRawFrame(rawBytes);
    const decodedBinary = decodePtyFrame(encodedBinary);
    expect(decodedBinary).toEqual({ kind: "raw", data: rawBytes });
  });

  it("round-trips all client and server 0x01 control frames", () => {
    const resize = encodePtyResizeFrame(132, 43);
    expect(resize[0]).toBe(PTY_FRAME_CONTROL);
    expect(decodePtyFrame(resize)).toEqual({
      kind: "control",
      control: { type: "resize", cols: 132, rows: 43 },
    });

    const sigint = encodePtySignalFrame("SIGINT");
    expect(decodePtyFrame(sigint)).toEqual({
      kind: "control",
      control: { type: "signal", signal: "SIGINT" },
    });

    const ack = encodePtyAckFrame(262144);
    expect(decodePtyFrame(ack)).toEqual({
      kind: "control",
      control: { type: "ack", bytes: 262144 },
    });

    const replayStart = encodePtyControlFrame({
      type: "replay_start",
      buffered_bytes: 41820,
      cols: 120,
      rows: 38,
    });
    expect(decodePtyFrame(replayStart)).toEqual({
      kind: "control",
      control: { type: "replay_start", buffered_bytes: 41820, cols: 120, rows: 38 },
    });

    const replayEnd = encodePtyControlFrame({ type: "replay_end" });
    expect(decodePtyFrame(replayEnd)).toEqual({
      kind: "control",
      control: { type: "replay_end" },
    });

    const exitedZero = encodePtyControlFrame({ type: "exited", exit_code: 0 });
    expect(decodePtyFrame(exitedZero)).toEqual({
      kind: "control",
      control: { type: "exited", exit_code: 0 },
    });

    const exitedNull = encodePtyControlFrame({ type: "exited", exit_code: null });
    expect(decodePtyFrame(exitedNull)).toEqual({
      kind: "control",
      control: { type: "exited", exit_code: null },
    });
  });

  it("rejects empty frames, unknown opcodes, and malformed control JSON", () => {
    expect(() => decodePtyFrame(new Uint8Array(0))).toThrow();
    expect(() => decodePtyFrame(new Uint8Array([0x02, 0x7b, 0x7d]))).toThrow(/opcode/i);
    expect(() => decodePtyFrame(new Uint8Array([0x01, 0x7b, 0x22]))).toThrow(/JSON/i);
    expect(() => decodePtyFrame(new TextEncoder().encode("\x01{\"not_type\":1}"))).toThrow(/type/i);
    expect(() => encodePtyResizeFrame(0, 24)).toThrow(RangeError);
    expect(() => encodePtyAckFrame(-1)).toThrow(RangeError);
  });

});

describe("PtyAckTracker & ParleyPtySocket flow-control accounting", () => {
  it("emits cumulative acks at watermark boundaries and flushes remainder on demand", () => {
    const tracker = new PtyAckTracker(1024);
    expect(tracker.recordReceived(400)).toBeNull();
    expect(tracker.unackedBytes).toBe(400);

    expect(tracker.recordReceived(623)).toBeNull();
    expect(tracker.unackedBytes).toBe(1023);

    // Crosses 1024 watermark -> returns cumulative received (1024)
    expect(tracker.recordReceived(1)).toBe(1024);
    expect(tracker.unackedBytes).toBe(0);
    expect(tracker.lastAckedBytes).toBe(1024);

    // Partial tail flushed explicitly (e.g., on timer or replay_end)
    expect(tracker.recordReceived(300)).toBeNull();
    expect(tracker.flushPending()).toBe(1324);
    expect(tracker.flushPending()).toBeNull();
    expect(PTY_ACK_WATERMARK_BYTES).toBe(256 * 1024);
  });

  it("streams replay + live frames over ParleyPtySocket and sends cumulative acks before 512 KiB server pause", () => {
    let createdWs: FakeWebSocket | null = null;
    const receivedChunks: Uint8Array[] = [];
    let replayStartMeta: { bufferedBytes: number; cols: number; rows: number } | null = null;
    let replayEnded = false;
    let exitCodeSeen: number | null | undefined = undefined;

    const ptySocket = new ParleyPtySocket({
      url: "ws://127.0.0.1:54918/v1/pty/pty_01/stream?replay=true",
      protocols: ["parley.v1", "bearer.secret-token"],
      ackWatermarkBytes: 1000,
      ackFlushIntervalMs: 0,
      webSocketFactory: (url, protocols) => {
        createdWs = new FakeWebSocket(url, protocols);
        return createdWs;
      },
      handlers: {
        onOutput: (chunk, consumed) => {
          receivedChunks.push(chunk);
          consumed();
        },
        onReplayStart: (info) => {
          replayStartMeta = info;
        },
        onReplayEnd: () => {
          replayEnded = true;
        },
        onExited: (code) => {
          exitCodeSeen = code;
        },
      },
    });

    ptySocket.connect();
    expect(createdWs).not.toBeNull();
    expect(createdWs!.protocols).toEqual(["parley.v1", "bearer.secret-token"]);
    createdWs!.open();

    createdWs!.receiveBinary(
      encodePtyControlFrame({ type: "replay_start", buffered_bytes: 1500, cols: 100, rows: 30 }),
    );
    createdWs!.receiveBinary(encodePtyRawFrame(new Uint8Array(600).fill(0x41)));
    expect(createdWs!.sentFrames).toHaveLength(0);

    // Crosses 1000-byte watermark at 1200 cumulative bytes -> auto-sends ack(1200)
    createdWs!.receiveBinary(encodePtyRawFrame(new Uint8Array(600).fill(0x42)));
    expect(createdWs!.sentFrames).toHaveLength(1);
    expect(decodePtyFrame(createdWs!.sentFrames[0]!)).toEqual({
      kind: "control",
      control: { type: "ack", bytes: 1200 },
    });

    // Remaining 300 replay bytes flushed immediately when replay_end arrives
    createdWs!.receiveBinary(encodePtyRawFrame(new Uint8Array(300).fill(0x43)));
    createdWs!.receiveBinary(encodePtyControlFrame({ type: "replay_end" }));
    expect(createdWs!.sentFrames).toHaveLength(2);
    expect(decodePtyFrame(createdWs!.sentFrames[1]!)).toEqual({
      kind: "control",
      control: { type: "ack", bytes: 1500 },
    });

    expect(replayStartMeta).toEqual({ bufferedBytes: 1500, cols: 100, rows: 30 });
    expect(replayEnded).toBe(true);
    expect(receivedChunks).toHaveLength(3);

    ptySocket.sendInput("ls -la\r");
    ptySocket.sendResize(140, 42);
    ptySocket.sendSignal("SIGINT");
    expect(decodePtyFrame(createdWs!.sentFrames[2]!)).toEqual({
      kind: "raw",
      data: new TextEncoder().encode("ls -la\r"),
    });
    expect(decodePtyFrame(createdWs!.sentFrames[3]!)).toEqual({
      kind: "control",
      control: { type: "resize", cols: 140, rows: 42 },
    });
    expect(decodePtyFrame(createdWs!.sentFrames[4]!)).toEqual({
      kind: "control",
      control: { type: "signal", signal: "SIGINT" },
    });

    createdWs!.receiveBinary(encodePtyControlFrame({ type: "exited", exit_code: 0 }));
    expect(exitCodeSeen).toBe(0);

    ptySocket.disconnect();
    expect(createdWs!.closedWith?.code).toBe(1000);
  });
  it("acknowledges only terminal-consumed bytes, including timer and replay-end flushes", () => {
    vi.useFakeTimers();
    const callbacks: Array<() => void> = [];
    const ws = new FakeWebSocket("ws://pty", []);
    const socket = new ParleyPtySocket({
      url: ws.url,
      protocols: [],
      ackWatermarkBytes: 1000,
      ackFlushIntervalMs: 50,
      webSocketFactory: () => ws,
      handlers: { onOutput: (_bytes, consumed) => callbacks.push(consumed) },
    });
    try {
      socket.connect();
      ws.open();
      ws.receiveBinary(encodePtyRawFrame(new Uint8Array(600)));
      ws.receiveBinary(encodePtyRawFrame(new Uint8Array(600)));
      ws.receiveBinary(encodePtyControlFrame({ type: "replay_end" }));
      vi.advanceTimersByTime(100);
      expect(ws.sentFrames).toHaveLength(0);

      callbacks[0]!();
      expect(ws.sentFrames).toHaveLength(0);
      callbacks[1]!();
      expect(ws.sentFrames.map(decodePtyFrame)).toEqual([
        { kind: "control", control: { type: "ack", bytes: 1200 } },
      ]);
      callbacks[1]!();
      ws.receiveBinary(encodePtyRawFrame(new Uint8Array(100)));
      vi.advanceTimersByTime(50);
      expect(ws.sentFrames).toHaveLength(1);
      callbacks[2]!();
      vi.advanceTimersByTime(50);
      expect(ws.sentFrames.map(decodePtyFrame)).toEqual([
        { kind: "control", control: { type: "ack", bytes: 1200 } },
        { kind: "control", control: { type: "ack", bytes: 1300 } },
      ]);
    } finally {
      socket.disconnect();
      vi.useRealTimers();
    }
  });

  it("ignores pending consumption callbacks from a previous socket attachment", () => {
    const sockets: FakeWebSocket[] = [];
    const callbacks: Array<() => void> = [];
    const socket = new ParleyPtySocket({
      url: "ws://pty",
      protocols: [],
      ackWatermarkBytes: 1,
      ackFlushIntervalMs: 0,
      webSocketFactory: (url, protocols) => {
        const ws = new FakeWebSocket(url, protocols);
        sockets.push(ws);
        return ws;
      },
      handlers: { onOutput: (_bytes, consumed) => callbacks.push(consumed) },
    });
    try {
      socket.connect();
      sockets[0]!.open();
      sockets[0]!.receiveBinary(encodePtyRawFrame("old"));
      socket.connect();
      sockets[1]!.open();
      callbacks[0]!();
      expect(sockets[1]!.sentFrames).toHaveLength(0);
      sockets[1]!.receiveBinary(encodePtyRawFrame("new"));
      callbacks[1]!();
      expect(sockets[1]!.sentFrames.map(decodePtyFrame)).toEqual([
        { kind: "control", control: { type: "ack", bytes: 3 } },
      ]);
    } finally {
      socket.disconnect();
    }
  });
});

describe("Store PTY session transitions & /v1/events sync", () => {
  it("handles spawn, active tab selection, exit notifications, reattach sync, and close removal", () => {
    const store = createParleyStore();

    const s1 = makeSession({
      session_id: "pty_01",
      label: "OMP (omp)",
      created_at_utc: "2026-11-11T10:00:00.000Z",
    });
    const s2 = makeSession({
      session_id: "pty_02",
      label: "Claude Code (claude)",
      created_at_utc: "2026-11-11T10:01:00.000Z",
    });

    // Spawn s1 & s2, activating s2
    store.getState().upsertPtySession(s1, true);
    expect(store.getState().activePtySessionId).toBe("pty_01");

    store.getState().upsertPtySession(s2, true);
    expect(store.getState().ptySessions.map((s) => s.session_id)).toEqual(["pty_01", "pty_02"]);
    expect(store.getState().activePtySessionId).toBe("pty_02");

    // pty.session_changed event marks s2 exited with exit code 1
    const applied = store.getState().applyPtySessionChanged({
      session_id: "pty_02",
      state: "exited",
      exit_code: 1,
    });
    expect(applied).toBe(true);
    const updatedS2 = store.getState().ptySessions.find((s) => s.session_id === "pty_02");
    expect(updatedS2?.is_running).toBe(false);
    expect(updatedS2?.exit_code).toBe(1);

    // Unknown session in pty.session_changed returns false so caller fetches GET /v1/pty/sessions
    expect(
      store.getState().applyPtySessionChanged({
        session_id: "pty_external_cli",
        state: "started",
      }),
    ).toBe(false);

    // Reload / reattach sync preserves active tab if still present, otherwise selects running tab
    const s3 = makeSession({
      session_id: "pty_03",
      label: "Codex (codex)",
      created_at_utc: "2026-11-11T10:02:00.000Z",
    });
    store.getState().setPtySessions([s3, s1]);
    expect(store.getState().ptySessions.map((s) => s.session_id)).toEqual(["pty_01", "pty_03"]);
    expect(store.getState().activePtySessionId).toBe("pty_01");

    // Closing active tab selects neighbor
    store.getState().removePtySession("pty_01");
    expect(store.getState().activePtySessionId).toBe("pty_03");
    store.getState().removePtySession("pty_03");
    expect(store.getState().activePtySessionId).toBeNull();
  });

  it("refreshPtySession updates freshness without activating sessions", () => {
    const store = createParleyStore();

    // A background poll introduces a new session while nothing is active:
    // refresh must NOT adopt it as the active terminal (unlike upsert's fallback).
    const s1 = makeSession({
      session_id: "pty_01",
      label: "OMP (omp)",
      created_at_utc: "2026-11-11T10:00:00.000Z",
    });
    store.getState().refreshPtySession(s1);
    expect(store.getState().ptySessions.map((s) => s.session_id)).toEqual(["pty_01"]);
    expect(store.getState().activePtySessionId).toBeNull();

    // Refreshing an existing session replaces it with the fresh object and
    // leaves the active selection untouched.
    const refreshed = {
      ...s1,
      is_running: true,
      last_output_utc: "2026-12-13T10:00:00.000Z",
    };
    store.getState().refreshPtySession(refreshed);
    expect(store.getState().ptySessions).toHaveLength(1);
    expect(store.getState().ptySessions[0]!.last_output_utc).toBe(
      "2026-12-13T10:00:00.000Z",
    );
    expect(store.getState().activePtySessionId).toBeNull();

    // A second session appended by a later refresh also stays inactive.
    const s2 = makeSession({
      session_id: "pty_02",
      label: "Claude Code (claude)",
      created_at_utc: "2026-11-11T10:01:00.000Z",
    });
    store.getState().refreshPtySession(s2);
    expect(store.getState().ptySessions.map((s) => s.session_id)).toEqual([
      "pty_01",
      "pty_02",
    ]);
    expect(store.getState().activePtySessionId).toBeNull();
  });

  it("parses /v1/events pty.session_changed envelopes and tracks ?since_seq cursor", () => {
    let fakeWs: FakeWebSocket | null = null;
    const seenPayloads: Array<{ session_id: string; state: string; exit_code?: number | null }> = [];

    const eventSocket = new ParleyEventSocket({
      buildUrl: (sinceSeq) =>
        `ws://127.0.0.1:54918/v1/events?vault_id=v_abc${sinceSeq !== null ? `&since_seq=${sinceSeq}` : ""}`,
      getProtocols: () => ["parley.v1", "bearer.tok"],
      webSocketFactory: (url, protocols) => {
        fakeWs = new FakeWebSocket(url, protocols);
        return fakeWs;
      },
      onEvent: () => {},
      onPtySessionChanged: (payload) => {
        seenPayloads.push(payload);
      },
    });

    eventSocket.start();
    expect(fakeWs!.url).toBe("ws://127.0.0.1:54918/v1/events?vault_id=v_abc");
    fakeWs!.open();

    fakeWs!.receiveText(
      JSON.stringify({
        seq: 7,
        timestamp_utc: "2026-11-11T10:05:00Z",
        vault_id: "v_abc",
        event: "hello",
      }),
    );
    // CLI parity (DaemonClient.cs): hello is a control frame — the cursor only
    // advances on processed ring events, so the initial seq survives hello.
    expect(eventSocket.currentSeq).toBeNull();

    const rawChanged = JSON.stringify({
      seq: 8,
      timestamp_utc: "2026-11-11T10:05:01Z",
      vault_id: "v_abc",
      event: "pty.session_changed",
      payload: {
        session_id: "pty_99",
        state: "exited",
        exit_code: 0,
      },
    });
    const parsedEnv = parseDomainEventEnvelope(rawChanged);
    expect(parsePtySessionChangedPayload(parsedEnv.payload)).toEqual({
      session_id: "pty_99",
      state: "exited",
      exit_code: 0,
    });

    fakeWs!.receiveText(rawChanged);
    expect(eventSocket.currentSeq).toBe(8);
    expect(seenPayloads).toEqual([
      {
        session_id: "pty_99",
        state: "exited",
        exit_code: 0,
      },
    ]);

    eventSocket.stop();
  });

  it("resumes an interrupted event replay from the last delivered event, not hello", () => {
    vi.useFakeTimers();
    const sockets: FakeWebSocket[] = [];
    const delivered: number[] = [];
    const cursors: number[] = [];
    const socket = new ParleyEventSocket({
      initialSinceSeq: 4,
      reconnectBaseDelayMs: 1,
      buildUrl: (seq) => `ws://events?since_seq=${seq}`,
      getProtocols: () => [],
      webSocketFactory: (url, protocols) => {
        const ws = new FakeWebSocket(url, protocols);
        sockets.push(ws);
        return ws;
      },
      onEvent: (event) => {
        if (event.event !== "hello") delivered.push(event.seq);
      },
      onCursorChange: (seq) => cursors.push(seq),
    });
    const event = (seq: number, name = "changed") => JSON.stringify({ seq, vault_id: "v", event: name });
    try {
      socket.start();
      sockets[0]!.open();
      sockets[0]!.receiveText(event(10, "hello"));
      expect(socket.currentSeq).toBe(4);
      sockets[0]!.receiveText(event(5));
      sockets[0]!.receiveText(event(6));
      sockets[0]!.close();
      vi.advanceTimersByTime(1);
      expect(sockets[1]!.url).toBe("ws://events?since_seq=6");
      sockets[1]!.open();
      sockets[1]!.receiveText(event(10, "hello"));
      expect(socket.currentSeq).toBe(6);
      for (let seq = 7; seq <= 10; seq++) sockets[1]!.receiveText(event(seq));
      expect(delivered).toEqual([5, 6, 7, 8, 9, 10]);
      expect(cursors).toEqual(delivered);
    } finally {
      socket.stop();
      vi.useRealTimers();
    }
  });

  it("resets a stale daemon cursor and replays the new sequence space from zero", () => {
    const store = createParleyStore();
    store.getState().setLastEventSeq(50);
    const sockets: FakeWebSocket[] = [];
    const delivered: number[] = [];
    const socket = new ParleyEventSocket({
      initialSinceSeq: store.getState().lastEventSeq,
      buildUrl: (seq) => `ws://events?since_seq=${seq}`,
      getProtocols: () => [],
      webSocketFactory: (url, protocols) => {
        const ws = new FakeWebSocket(url, protocols);
        sockets.push(ws);
        return ws;
      },
      onEvent: (event) => {
        if (event.event !== "hello") delivered.push(event.seq);
      },
      onCursorChange: (seq) => store.getState().setLastEventSeq(seq),
    });
    const event = (seq: number, name = "changed") => JSON.stringify({ seq, vault_id: "v", event: name });
    try {
      socket.start();
      sockets[0]!.open();
      sockets[0]!.receiveText(event(3, "hello"));
      expect(sockets[0]!.closedWith?.code).toBe(1000);
      expect(sockets[1]!.url).toBe("ws://events?since_seq=0");
      expect(store.getState().lastEventSeq).toBe(0);
      sockets[1]!.open();
      sockets[1]!.receiveText(event(3, "hello"));
      expect(socket.currentSeq).toBe(0);
      for (let seq = 1; seq <= 3; seq++) sockets[1]!.receiveText(event(seq));
      expect(delivered).toEqual([1, 2, 3]);
      expect(store.getState().lastEventSeq).toBe(3);
    } finally {
      socket.stop();
    }
  });

  it("merges built-in and custom agent presets in settings", () => {
    const merged = mergeParleySettings({
      daemonBinaryPath: "C:/bin/parley.exe",
      autoSubmitBatch: false,
      defaultPresetId: "custom_aider",
      agentPresets: [
        { id: "omp", label: "OMP (omp)", command: "omp --profile fast" },
        { id: "custom_aider", label: "Aider", command: "aider" },
      ],
    });

    expect(merged.daemonBinaryPath).toBe("C:/bin/parley.exe");
    expect(merged.autoSubmitBatch).toBe(false);
    expect(merged.defaultPresetId).toBe("custom_aider");
    expect(merged.agentPresets.length).toBe(BUILTIN_AGENT_PRESETS.length + 1);
    expect(merged.agentPresets.find((p) => p.id === "omp")?.command).toBe("omp --profile fast");
    expect(merged.agentPresets.find((p) => p.id === "custom_aider")?.builtIn).toBe(false);
  });
});
