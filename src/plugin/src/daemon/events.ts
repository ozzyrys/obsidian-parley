import type { DomainEventEnvelopeDto, PtySessionChangedPayloadDto } from "../protocol";
import type { WebSocketFactory, WebSocketLike } from "./ptySocket";

export interface ParleyEventSocketOptions {
  readonly buildUrl: (sinceSeq: number | null) => string;
  readonly getProtocols: () => readonly string[];
  readonly initialSinceSeq?: number | null;
  readonly reconnectBaseDelayMs?: number;
  readonly reconnectMaxDelayMs?: number;
  readonly webSocketFactory?: WebSocketFactory;
  onEvent(envelope: DomainEventEnvelopeDto): void;
  onPtySessionChanged?(payload: PtySessionChangedPayloadDto, envelope: DomainEventEnvelopeDto): void;
  onConnectionChange?(connected: boolean): void;
  onCursorChange?(seq: number): void;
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
    !("vault_id" in parsed) ||
    typeof parsed.vault_id !== "string" ||
    !("event" in parsed) ||
    typeof parsed.event !== "string"
  ) {
    throw new Error("Domain event envelope missing required fields ('seq', 'vault_id', 'event').");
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

export class ParleyEventSocket {
  private ws: WebSocketLike | null = null;
  private reconnectTimer: NodeJS.Timeout | null = null;
  private reconnectAttempt = 0;
  private lastSeq: number | null;
  private stopped = false;
  private readonly options: ParleyEventSocketOptions;

  constructor(options: ParleyEventSocketOptions) {
    this.options = options;
    this.lastSeq = options.initialSinceSeq ?? null;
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
        if (envelope.event === "hello") {
          if (this.lastSeq !== null && envelope.seq < this.lastSeq) {
            // A restarted daemon has a new sequence space. Subscribe from its beginning.
            this.lastSeq = 0;
            this.options.onCursorChange?.(0);
            this.openSocket();
            return;
          }
          this.options.onEvent(envelope);
          if (this.lastSeq === null) {
            this.lastSeq = envelope.seq;
            this.options.onCursorChange?.(envelope.seq);
          }
          return;
        }
        if (this.lastSeq !== null && envelope.seq <= this.lastSeq) {
          return;
        }

        this.options.onEvent(envelope);
        if (envelope.event === "pty.session_changed") {
          const parsedPty = parsePtySessionChangedPayload(envelope.payload);
          if (parsedPty) {
            this.options.onPtySessionChanged?.(parsedPty, envelope);
          }
        }
        this.lastSeq = envelope.seq;
        this.options.onCursorChange?.(envelope.seq);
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
        this.options.onConnectionChange?.(false);
        this.scheduleReconnect();
      }
    };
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
