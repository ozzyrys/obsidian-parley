export const PTY_FRAME_RAW = 0x00;
export const PTY_FRAME_CONTROL = 0x01;

export const PTY_HIGH_WATERMARK_BYTES = 512 * 1024;
export const PTY_ACK_WATERMARK_BYTES = 256 * 1024;
export const PTY_ACK_FLUSH_INTERVAL_MS = 250;

/**
 * Bounded auto-reconnect policy for PTY stream sockets (slice-3 follow-up:
 * a server-side drop — slow-client policy or stop-deadline abort — must not
 * leave the pane silent until a manual reconnect).
 */
export const PTY_RECONNECT_MAX_ATTEMPTS = 5;
export const PTY_RECONNECT_BASE_DELAY_MS = 500;
export const PTY_RECONNECT_MAX_DELAY_MS = 8000;

/**
 * Exponential backoff delay for PTY stream reconnect attempt N (0-based).
 * Returns null once the bounded retry budget is exhausted; the caller then
 * surfaces a Notice and keeps the manual reconnect affordance.
 */
export function ptyReconnectDelayMs(attempt: number): number | null {
  if (attempt >= PTY_RECONNECT_MAX_ATTEMPTS) {
    return null;
  }
  return Math.min(
    PTY_RECONNECT_MAX_DELAY_MS,
    PTY_RECONNECT_BASE_DELAY_MS * 2 ** attempt,
  );
}

export type PtyReconnectOutcome =
  | { readonly kind: "skip" }
  | { readonly kind: "exhausted" }
  | { readonly kind: "retry"; readonly delayMs: number; readonly attempt: number };

/**
 * Per-attachment PTY stream reconnect state (slice-6 P0): the session-exit
 * gate must live with the attempt budget, because a NORMAL shell exit sends
 * the `exited` control frame and THEN closes the socket — and `replay_end`
 * resets the attempt budget before `onClose` runs. An ungated close would
 * therefore reconnect forever on every exited tab (replay → exited → close).
 * One instance per socket attachment; a new session (or pane remount) gets a
 * fresh policy.
 */
export class PtyReconnectPolicy {
  private attempt = 0;
  private sessionExited = false;

  /** `replay_end`: the full snapshot rendered — restart the attempt budget. */
  markReplayEnd(): void {
    this.attempt = 0;
  }

  /** The server announced process exit: suppress any further auto-reconnect. */
  markExited(): void {
    this.sessionExited = true;
  }

  /**
   * Consume the socket's onClose. "skip" means the session exited (the server
   * closes after `exited` — reconnecting would replay the dead session and
   * loop); "exhausted" means the bounded retry budget is spent; otherwise the
   * returned delay/attempt drives the scheduled reconnect.
   */
  onClose(): PtyReconnectOutcome {
    if (this.sessionExited) {
      return { kind: "skip" };
    }
    const delayMs = ptyReconnectDelayMs(this.attempt);
    if (delayMs === null) {
      return { kind: "exhausted" };
    }
    this.attempt += 1;
    return { kind: "retry", delayMs, attempt: this.attempt };
  }
}

export type PtyClientControlFrame =
  | {
      readonly type: "resize";
      readonly cols: number;
      readonly rows: number;
    }
  | {
      readonly type: "signal";
      readonly signal: string;
    }
  | {
      readonly type: "ack";
      readonly bytes: number;
    };

export type PtyServerControlFrame =
  | {
      readonly type: "replay_start";
      readonly buffered_bytes: number;
      readonly cols: number;
      readonly rows: number;
    }
  | {
      readonly type: "replay_end";
    }
  | {
      readonly type: "exited";
      readonly exit_code: number | null;
    };

export type DecodedPtyFrame =
  | {
      readonly kind: "raw";
      readonly data: Uint8Array;
    }
  | {
      readonly kind: "control";
      readonly control: PtyServerControlFrame | PtyClientControlFrame;
    };

const utf8Encoder = new TextEncoder();
const utf8Decoder = new TextDecoder("utf-8", { fatal: true });

export function encodePtyRawFrame(data: Uint8Array | string): Uint8Array {
  const bytes = typeof data === "string" ? utf8Encoder.encode(data) : data;
  const frame = new Uint8Array(bytes.byteLength + 1);
  frame[0] = PTY_FRAME_RAW;
  frame.set(bytes, 1);
  return frame;
}

export function encodePtyControlFrame(control: PtyClientControlFrame | PtyServerControlFrame): Uint8Array {
  const jsonBytes = utf8Encoder.encode(JSON.stringify(control));
  const frame = new Uint8Array(jsonBytes.byteLength + 1);
  frame[0] = PTY_FRAME_CONTROL;
  frame.set(jsonBytes, 1);
  return frame;
}

export function encodePtyResizeFrame(cols: number, rows: number): Uint8Array {
  if (!Number.isInteger(cols) || cols < 1 || !Number.isInteger(rows) || rows < 1) {
    throw new RangeError(`Invalid PTY dimensions: cols=${cols}, rows=${rows}`);
  }
  return encodePtyControlFrame({ type: "resize", cols, rows });
}

export function encodePtySignalFrame(signal: string): Uint8Array {
  if (signal.trim().length === 0) {
    throw new Error("PTY signal name must not be empty.");
  }
  return encodePtyControlFrame({ type: "signal", signal });
}

export function encodePtyAckFrame(bytes: number): Uint8Array {
  if (!Number.isFinite(bytes) || bytes < 0 || !Number.isInteger(bytes)) {
    throw new RangeError(`Invalid PTY ack byte count: ${bytes}`);
  }
  return encodePtyControlFrame({ type: "ack", bytes });
}

function parsePtyControlPayload(parsed: unknown): PtyServerControlFrame | PtyClientControlFrame {
  if (typeof parsed !== "object" || parsed === null || !("type" in parsed)) {
    throw new Error("PTY control frame JSON must contain a string 'type' discriminator.");
  }
  const discriminator = parsed.type;
  if (typeof discriminator !== "string" || discriminator.length === 0) {
    throw new Error("PTY control frame 'type' must be a non-empty string.");
  }

  switch (discriminator) {
    case "replay_start": {
      const bufferedBytes = "buffered_bytes" in parsed && typeof parsed.buffered_bytes === "number" ? parsed.buffered_bytes : 0;
      const cols = "cols" in parsed && typeof parsed.cols === "number" ? parsed.cols : 80;
      const rows = "rows" in parsed && typeof parsed.rows === "number" ? parsed.rows : 24;
      return { type: "replay_start", buffered_bytes: bufferedBytes, cols, rows };
    }
    case "replay_end":
      return { type: "replay_end" };
    case "exited": {
      const exitCode = "exit_code" in parsed && typeof parsed.exit_code === "number" ? parsed.exit_code : null;
      return { type: "exited", exit_code: exitCode };
    }
    case "resize": {
      if (!("cols" in parsed) || typeof parsed.cols !== "number" || !("rows" in parsed) || typeof parsed.rows !== "number") {
        throw new Error("PTY resize control frame requires numeric 'cols' and 'rows'.");
      }
      return { type: "resize", cols: parsed.cols, rows: parsed.rows };
    }
    case "signal": {
      if (!("signal" in parsed) || typeof parsed.signal !== "string") {
        throw new Error("PTY signal control frame requires string 'signal'.");
      }
      return { type: "signal", signal: parsed.signal };
    }
    case "ack": {
      if (!("bytes" in parsed) || typeof parsed.bytes !== "number") {
        throw new Error("PTY ack control frame requires numeric 'bytes'.");
      }
      return { type: "ack", bytes: parsed.bytes };
    }
    default:
      throw new Error(`Unsupported PTY control frame type: '${discriminator}'`);
  }
}

export function decodePtyFrame(message: ArrayBufferLike | Uint8Array): DecodedPtyFrame {
  const view =
    message instanceof Uint8Array
      ? message
      : new Uint8Array(message);
  if (view.byteLength < 1) {
    throw new Error("PTY binary WebSocket frame cannot be empty.");
  }

  const opcode = view[0];
  const payload = view.subarray(1);

  if (opcode === PTY_FRAME_RAW) {
    return { kind: "raw", data: payload };
  }

  if (opcode === PTY_FRAME_CONTROL) {
    let parsed: unknown;
    try {
      parsed = JSON.parse(utf8Decoder.decode(payload));
    } catch (err) {
      throw new Error(
        `Invalid UTF-8 JSON in PTY control frame: ${err instanceof Error ? err.message : String(err)}`,
      );
    }

    return {
      kind: "control",
      control: parsePtyControlPayload(parsed),
    };
  }

  throw new Error(`Unsupported PTY WebSocket frame opcode: 0x${opcode?.toString(16).padStart(2, "0")}`);
}

export class PtyAckTracker {
  private cumulativeReceived = 0;
  private lastAcked = 0;
  private readonly watermarkBytes: number;

  constructor(watermarkBytes: number = PTY_ACK_WATERMARK_BYTES) {
    if (!Number.isInteger(watermarkBytes) || watermarkBytes < 1) {
      throw new RangeError(`Ack watermark must be a positive integer, got ${watermarkBytes}`);
    }
    this.watermarkBytes = watermarkBytes;
  }

  get totalReceivedBytes(): number {
    return this.cumulativeReceived;
  }

  get lastAckedBytes(): number {
    return this.lastAcked;
  }

  get unackedBytes(): number {
    return this.cumulativeReceived - this.lastAcked;
  }

  /**
   * Records raw PTY payload bytes consumed by the terminal (excluding the 0x00 opcode byte,
   * matching the server's `counters.TotalSent += chunk.Length` accounting).
   * Returns the cumulative byte count to acknowledge when the watermark is reached, or null.
   */
  recordReceived(payloadByteLength: number): number | null {
    if (payloadByteLength <= 0) {
      return null;
    }
    this.cumulativeReceived += payloadByteLength;
    if (this.cumulativeReceived - this.lastAcked >= this.watermarkBytes) {
      this.lastAcked = this.cumulativeReceived;
      return this.lastAcked;
    }
    return null;
  }

  /**
   * Flushes any pending unacknowledged bytes (e.g., on periodic timer or replay_end).
   */
  flushPending(): number | null {
    if (this.cumulativeReceived > this.lastAcked) {
      this.lastAcked = this.cumulativeReceived;
      return this.lastAcked;
    }
    return null;
  }

  reset(): void {
    this.cumulativeReceived = 0;
    this.lastAcked = 0;
  }
}

export interface WebSocketLike {
  binaryType: BinaryType;
  readonly readyState: number;
  onopen: ((ev: Event) => unknown) | null;
  onmessage: ((ev: MessageEvent) => unknown) | null;
  onerror: ((ev: Event) => unknown) | null;
  onclose: ((ev: CloseEvent) => unknown) | null;
  send(data: string | ArrayBufferLike | Blob | ArrayBufferView): void;
  close(code?: number, reason?: string): void;
}

export type WebSocketFactory = (url: string, protocols: string[]) => WebSocketLike;

export interface ParleyPtySocketHandlers {
  onOutput(data: Uint8Array, consumed: () => void): void;
  onReplayStart?(info: { bufferedBytes: number; cols: number; rows: number }): void;
  onReplayEnd?(): void;
  onExited?(exitCode: number | null): void;
  onOpen?(): void;
  onClose?(ev: { code: number; reason: string; wasClean: boolean }): void;
  onError?(error: unknown): void;
}

export interface ParleyPtySocketOptions {
  readonly url: string;
  readonly protocols: readonly string[];
  readonly handlers: ParleyPtySocketHandlers;
  readonly ackWatermarkBytes?: number;
  readonly ackFlushIntervalMs?: number;
  readonly webSocketFactory?: WebSocketFactory;
}

const WS_OPEN = 1;

export class ParleyPtySocket {
  private ws: WebSocketLike | null = null;
  private ackTimer: NodeJS.Timeout | null = null;
  private disposed = false;
  private readonly ackTracker: PtyAckTracker;
  private readonly options: ParleyPtySocketOptions;

  constructor(options: ParleyPtySocketOptions) {
    this.options = options;
    this.ackTracker = new PtyAckTracker(options.ackWatermarkBytes ?? PTY_ACK_WATERMARK_BYTES);
  }

  get isConnected(): boolean {
    return this.ws !== null && this.ws.readyState === WS_OPEN;
  }

  connect(): void {
    if (this.disposed) {
      throw new Error("ParleyPtySocket has been disposed.");
    }
    this.cleanupSocket();
    this.ackTracker.reset();

    const factory: WebSocketFactory =
      this.options.webSocketFactory ?? ((url, protocols) => new WebSocket(url, protocols));
    const ws = factory(this.options.url, [...this.options.protocols]);
    ws.binaryType = "arraybuffer";
    this.ws = ws;

    ws.onopen = () => {
      if (this.disposed || this.ws !== ws) {
        return;
      }
      const flushMs = this.options.ackFlushIntervalMs ?? PTY_ACK_FLUSH_INTERVAL_MS;
      if (flushMs > 0) {
        this.ackTimer = setInterval(() => {
          this.flushPendingAck();
        }, flushMs);
      }
      this.options.handlers.onOpen?.();
    };

    ws.onmessage = (ev: MessageEvent) => {
      if (this.disposed || this.ws !== ws) {
        return;
      }
      try {
        const rawData: unknown = ev.data;
        if (!(rawData instanceof ArrayBuffer) && !(rawData instanceof Uint8Array)) {
          return;
        }
        const frame = decodePtyFrame(rawData);
        if (frame.kind === "raw") {
          if (frame.data.byteLength > 0) {
            let consumed = false;
            this.options.handlers.onOutput(frame.data, () => {
              if (consumed || this.disposed || this.ws !== ws) {
                return;
              }
              consumed = true;
              const ackBytes = this.ackTracker.recordReceived(frame.data.byteLength);
              if (ackBytes !== null) {
                this.sendFrame(encodePtyAckFrame(ackBytes));
              }
            });
          }
          return;
        }

        const ctrl = frame.control;
        switch (ctrl.type) {
          case "replay_start":
            this.options.handlers.onReplayStart?.({
              bufferedBytes: ctrl.buffered_bytes,
              cols: ctrl.cols,
              rows: ctrl.rows,
            });
            break;
          case "replay_end": {
            this.flushPendingAck();
            this.options.handlers.onReplayEnd?.();
            break;
          }
          case "exited":
            this.options.handlers.onExited?.(ctrl.exit_code);
            break;
        }
      } catch (err) {
        this.options.handlers.onError?.(err);
      }
    };

    ws.onerror = (ev: Event) => {
      if (this.disposed || this.ws !== ws) {
        return;
      }
      this.options.handlers.onError?.(ev);
    };

    ws.onclose = (ev: CloseEvent) => {
      if (this.ws !== ws) {
        return;
      }
      this.clearAckTimer();
      this.ws = null;
      if (!this.disposed) {
        this.options.handlers.onClose?.({
          code: ev.code,
          reason: ev.reason,
          wasClean: ev.wasClean,
        });
      }
    };
  }

  sendInput(data: Uint8Array | string): boolean {
    const frame = encodePtyRawFrame(data);
    if (frame.byteLength <= 1) {
      return true;
    }
    return this.sendFrame(frame);
  }

  sendResize(cols: number, rows: number): boolean {
    if (!Number.isInteger(cols) || cols < 1 || !Number.isInteger(rows) || rows < 1) {
      return false;
    }
    return this.sendFrame(encodePtyResizeFrame(cols, rows));
  }

  sendSignal(signal: string): boolean {
    return this.sendFrame(encodePtySignalFrame(signal));
  }

  disconnect(): void {
    this.disposed = true;
    this.cleanupSocket();
  }

  private flushPendingAck(): void {
    if (!this.isConnected) {
      return;
    }
    const ackBytes = this.ackTracker.flushPending();
    if (ackBytes !== null) {
      this.sendFrame(encodePtyAckFrame(ackBytes));
    }
  }

  private sendFrame(frame: Uint8Array): boolean {
    if (!this.ws || this.ws.readyState !== WS_OPEN) {
      return false;
    }
    try {
      this.ws.send(frame);
      return true;
    } catch (err) {
      this.options.handlers.onError?.(err);
      return false;
    }
  }

  private clearAckTimer(): void {
    if (this.ackTimer !== null) {
      clearInterval(this.ackTimer);
      this.ackTimer = null;
    }
  }

  private cleanupSocket(): void {
    this.clearAckTimer();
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
