import type { DomainEventEnvelopeDto, PtySessionChangedPayloadDto } from "../protocol";
import type { WebSocketFactory, WebSocketLike } from "./ptySocket";

export interface ParleyEventSocketOptions {
  readonly buildUrl: (sinceSeq: number | null) => string;
  readonly getProtocols: () => readonly string[];
  readonly initialSinceSeq?: number | null;
  /** instance_id remembered from a previous socket generation (daemon-restart tracking). */
  readonly initialInstanceId?: string | null;
  /** When set, envelopes for a different vault are rejected instead of dispatched. */
  readonly expectedVaultId?: string;
  readonly reconnectBaseDelayMs?: number;
  readonly reconnectMaxDelayMs?: number;
  readonly webSocketFactory?: WebSocketFactory;
  onEvent(envelope: DomainEventEnvelopeDto): void;
  onPtySessionChanged?(payload: PtySessionChangedPayloadDto, envelope: DomainEventEnvelopeDto): void;
  onConnectionChange?(connected: boolean): void;
  onCursorChange?(seq: number): void;
  /** The hello frame carried a (new) daemon instance_id. */
  onInstanceId?(instanceId: string): void;
  /** A ring event arrived with seq > lastSeq + 1 — events were missed; resync. */
  onSeqGap?(receivedSeq: number): void;
  /** N consecutive reconnect failures — the host should re-resolve the daemon endpoint. */
  onReconnectEscalate?(consecutiveFailures: number): void;
  onError?(error: unknown): void;
}

const utf8Decoder = new TextDecoder("utf-8");

export function parseDomainEventEnvelope(raw: string): DomainEventEnvelopeDto {
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch (err) {
    throw new Error(
      `Malformed domain event JSON: ${err instanceof Error ? err.message : String(err)}`,
    );
  }

  if (
    typeof parsed !== "object" ||
    parsed === null ||
    !("seq" in parsed) ||
    typeof parsed.seq !== "number" ||
    !Number.isSafeInteger(parsed.seq) ||
    parsed.seq < 0 ||
    !("vault_id" in parsed) ||
    typeof parsed.vault_id !== "string" ||
    parsed.vault_id.length === 0 ||
    !("event" in parsed) ||
    typeof parsed.event !== "string"
  ) {
    throw new Error(
      "Domain event envelope invalid: 'seq' must be a non-negative safe integer, 'vault_id' a non-empty string, 'event' a string.",
    );
  }

  const timestampUtc =
    "timestamp_utc" in parsed && typeof parsed.timestamp_utc === "string"
      ? parsed.timestamp_utc
      : "";
  const filePath =
    "file_path" in parsed && typeof parsed.file_path === "string" ? parsed.file_path : null;
  const threadId =
    "thread_id" in parsed && typeof parsed.thread_id === "string" ? parsed.thread_id : null;
  const batchId =
    "batch_id" in parsed && typeof parsed.batch_id === "string" ? parsed.batch_id : null;
  const payload = "payload" in parsed ? parsed.payload : undefined;

  return {
    seq: parsed.seq,
    timestamp_utc: timestampUtc,
    vault_id: parsed.vault_id,
    event: parsed.event,
    file_path: filePath,
    thread_id: threadId,
    batch_id: batchId,
    payload,
  };
}

export function parsePtySessionChangedPayload(payload: unknown): PtySessionChangedPayloadDto | null {
  if (typeof payload !== "object" || payload === null) {
    return null;
  }
  if (!("session_id" in payload) || typeof payload.session_id !== "string") {
    return null;
  }
  if (!("state" in payload) || (payload.state !== "started" && payload.state !== "exited")) {
    return null;
  }
  const exitCode =
    "exit_code" in payload && typeof payload.exit_code === "number" ? payload.exit_code : null;
  return {
    session_id: payload.session_id,
    state: payload.state,
    exit_code: exitCode,
  };
}

/** Consecutive event-socket reconnect failures before the host re-resolves the endpoint (CLI parity: 3). */
const RECONNECT_ESCALATION_THRESHOLD = 3;

function extractHelloInstanceId(payload: unknown): string | null {
  if (typeof payload !== "object" || payload === null) {
    return null;
  }
  if (!("instance_id" in payload) || typeof payload.instance_id !== "string") {
    return null;
  }
  return payload.instance_id.length > 0 ? payload.instance_id : null;
}

export class ParleyEventSocket {
  private ws: WebSocketLike | null = null;
  private reconnectTimer: NodeJS.Timeout | null = null;
  private reconnectAttempt = 0;
  private lastSeq: number | null;
  private stopped = false;
  private readonly options: ParleyEventSocketOptions;
  private instanceId: string | null;
  private consecutiveFailures = 0;

  constructor(options: ParleyEventSocketOptions) {
    this.options = options;
    this.lastSeq = options.initialSinceSeq ?? null;
    this.instanceId = options.initialInstanceId ?? null;
  }

  get currentSeq(): number | null {
    return this.lastSeq;
  }

  start(): void {
    this.stopped = false;
    this.openSocket();
  }

  stop(): void {
    this.stopped = true;
    this.clearReconnectTimer();
    this.teardownSocket();
  }

  private openSocket(): void {
    if (this.stopped) {
      return;
    }
    this.clearReconnectTimer();
    this.teardownSocket();

    const url = this.options.buildUrl(this.lastSeq);
    const protocols = [...this.options.getProtocols()];
    const factory: WebSocketFactory =
      this.options.webSocketFactory ?? ((u, p) => new WebSocket(u, p));

    let ws: WebSocketLike;
    try {
      ws = factory(url, protocols);
    } catch (err) {
      this.noteConnectFailure();
      this.options.onError?.(err);
      this.scheduleReconnect();
      return;
    }

    this.ws = ws;

    ws.onopen = () => {
      if (this.stopped || this.ws !== ws) {
        return;
      }
      this.reconnectAttempt = 0;
      this.consecutiveFailures = 0;
      this.options.onConnectionChange?.(true);
    };

    ws.onmessage = (ev: MessageEvent) => {
      if (this.stopped || this.ws !== ws) {
        return;
      }
      try {
        const rawData: unknown = ev.data;
        let text: string;
        if (typeof rawData === "string") {
          text = rawData;
        } else if (rawData instanceof ArrayBuffer) {
          text = utf8Decoder.decode(new Uint8Array(rawData));
        } else if (rawData instanceof Uint8Array) {
          text = utf8Decoder.decode(rawData);
        } else {
          return;
        }

        const envelope = parseDomainEventEnvelope(text);
        const expectedVaultId = this.options.expectedVaultId;
        if (expectedVaultId !== undefined && envelope.vault_id !== expectedVaultId) {
          // Wrong-vault envelopes must not advance the resume cursor or reach the host.
          this.options.onError?.(
            new Error(
              `Domain event envelope for unexpected vault '${envelope.vault_id}' (expected '${expectedVaultId}').`,
            ),
          );
          return;
        }

        // Incarnation detection (MIN-CLI-2 parity with the CLI's StreamEventsAsync):
        // a restarted daemon has a new instance_id and its seq ring restarts. Reset
        // the cursor so the resubscribe replays the new ring from the start instead
        // of dialing ahead with a stale since_seq.
        const isHello = envelope.event === "hello";
        let incarnationChanged = false;
        if (isHello) {
          const instanceId = extractHelloInstanceId(envelope.payload);
          if (instanceId !== null) {
            if (this.instanceId !== null && instanceId !== this.instanceId) {
              incarnationChanged = true;
            }
            this.instanceId = instanceId;
            this.options.onInstanceId?.(instanceId);
          }
        }
        if (!incarnationChanged && this.lastSeq !== null && envelope.seq < this.lastSeq) {
          // Defensive fallback for daemons without instance_id in hello: seq only
          // regresses across daemon incarnations.
          incarnationChanged = true;
        }
        if (incarnationChanged) {
          this.lastSeq = 0;
          this.options.onCursorChange?.(0);
          this.openSocket();
          return;
        }

        if (isHello) {
          // hello is a control frame whose Seq is the ring's CURRENT seq, not a
          // processed ring event. Advancing the cursor from it would make the
          // immediately-following replay frames (seqs <= current) look like seq
          // regressions, so only ring events advance the resume cursor.
          this.options.onEvent(envelope);
          return;
        }
        if (this.lastSeq !== null && envelope.seq <= this.lastSeq) {
          return;
        }
        const seqGap = this.lastSeq !== null && envelope.seq > this.lastSeq + 1;

        this.options.onEvent(envelope);
        if (envelope.event === "pty.session_changed") {
          const parsedPty = parsePtySessionChangedPayload(envelope.payload);
          if (parsedPty) {
            this.options.onPtySessionChanged?.(parsedPty, envelope);
          }
        }
        this.lastSeq = envelope.seq;
        this.options.onCursorChange?.(envelope.seq);
        if (seqGap) {
          // Events were missed between the last processed seq and this one; the
          // host resyncs over REST so the store cannot silently drop the window.
          this.options.onSeqGap?.(envelope.seq);
        }
      } catch (err) {
        this.options.onError?.(err);
      }
    };

    ws.onerror = (ev: Event) => {
      if (this.stopped || this.ws !== ws) {
        return;
      }
      this.options.onError?.(ev);
    };

    ws.onclose = () => {
      if (this.ws !== ws) {
        return;
      }
      this.ws = null;
      if (!this.stopped) {
        this.noteConnectFailure();
        this.options.onConnectionChange?.(false);
        this.scheduleReconnect();
      }
    };
  }

  private noteConnectFailure(): void {
    this.consecutiveFailures += 1;
    if (this.consecutiveFailures >= RECONNECT_ESCALATION_THRESHOLD) {
      const failures = this.consecutiveFailures;
      this.consecutiveFailures = 0;
      this.options.onReconnectEscalate?.(failures);
    }
  }

  private scheduleReconnect(): void {
    if (this.stopped || this.reconnectTimer !== null) {
      return;
    }
    const base = this.options.reconnectBaseDelayMs ?? 500;
    const max = this.options.reconnectMaxDelayMs ?? 8000;
    const delayMs = Math.min(max, base * 2 ** Math.min(this.reconnectAttempt, 6));
    this.reconnectAttempt += 1;
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      this.openSocket();
    }, delayMs);
  }

  private clearReconnectTimer(): void {
    if (this.reconnectTimer !== null) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
  }

  private teardownSocket(): void {
    const current = this.ws;
    this.ws = null;
    if (current) {
      current.onopen = null;
      current.onmessage = null;
      current.onerror = null;
      current.onclose = null;
      try {
        current.close(1000, "client detach");
      } catch {
        // Ignore teardown close errors.
      }
    }
  }
}
