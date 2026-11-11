import { FitAddon } from "@xterm/addon-fit";
import { WebglAddon } from "@xterm/addon-webgl";
import { type IDisposable, type ITheme, Terminal } from "@xterm/xterm";
import { useEffect, useRef, type DragEvent } from "react";
import type { ParleyDaemonClient } from "../daemon/client";
import { ParleyPtySocket } from "../daemon/ptySocket";

export interface XtermPaneProps {
  readonly sessionId: string;
  readonly isActive: boolean;
  readonly isRunning: boolean;
  readonly client: ParleyDaemonClient | null;
  onSessionExited(sessionId: string, exitCode: number | null): void;
}

const RESIZE_DEBOUNCE_MS = 60;

export function quoteShellPath(rawPath: string): string {
  const trimmed = rawPath.trim();
  if (trimmed.length === 0) {
    return "";
  }
  if (/^[A-Za-z0-9_./:-]+$/.test(trimmed)) {
    return trimmed;
  }
  if (process.platform === "win32") {
    return `'${trimmed.replace(/'/g, "''")}'`;
  }
  return `'${trimmed.replace(/'/g, "'\\''")}'`;
}

export function extractDroppedPaths(dataTransfer: DataTransfer): string[] {
  const paths: string[] = [];

  const obsidianUri =
    dataTransfer.getData("text/uri-list") || dataTransfer.getData("text/plain");
  if (obsidianUri && obsidianUri.startsWith("obsidian://open?")) {
    try {
      const parsed = new URL(obsidianUri);
      const fileParam = parsed.searchParams.get("file");
      if (fileParam) {
        paths.push(fileParam);
        return paths;
      }
    } catch {
      // Fall through to file/plain handling.
    }
  }

  if (dataTransfer.files && dataTransfer.files.length > 0) {
    for (let i = 0; i < dataTransfer.files.length; i++) {
      const file = dataTransfer.files.item(i);
      if (!file) {
        continue;
      }
      if ("path" in file && typeof file.path === "string" && file.path.length > 0) {
        paths.push(file.path);
      } else if (file.name) {
        paths.push(file.name);
      }
    }
    if (paths.length > 0) {
      return paths;
    }
  }

  const plain = dataTransfer.getData("text/plain")?.trim();
  if (plain) {
    paths.push(plain);
  }
  return paths;
}

function resolveObsidianXtermTheme(hostEl: HTMLElement): ITheme {
  const docEl = hostEl.ownerDocument?.body ?? document.body;
  const computed = getComputedStyle(docEl);
  const readVar = (name: string, fallback: string): string => {
    const val = computed.getPropertyValue(name).trim();
    return val.length > 0 ? val : fallback;
  };

  const isDark = docEl.classList.contains("theme-dark");
  const background = readVar("--background-primary", isDark ? "#1e1e1e" : "#ffffff");
  const foreground = readVar("--text-normal", isDark ? "#d4d4d4" : "#222222");
  const accent = readVar("--color-accent", isDark ? "#7f6df2" : "#6c56f5");
  const selectionBg = readVar(
    "--text-selection",
    isDark ? "rgba(127, 109, 242, 0.35)" : "rgba(108, 86, 245, 0.25)",
  );

  return {
    background,
    foreground,
    cursor: accent,
    cursorAccent: background,
    selectionBackground: selectionBg,
    black: isDark ? "#1e1e1e" : "#2e3436",
    red: readVar("--color-red", "#e06c75"),
    green: readVar("--color-green", "#98c379"),
    yellow: readVar("--color-yellow", "#e5c07b"),
    blue: readVar("--color-blue", "#61afef"),
    magenta: readVar("--color-purple", "#c678dd"),
    cyan: readVar("--color-cyan", "#56b6c2"),
    white: isDark ? "#dcdfe4" : "#d3d7cf",
    brightBlack: readVar("--text-faint", isDark ? "#5c6370" : "#888a85"),
    brightRed: readVar("--color-red", "#ef596f"),
    brightGreen: readVar("--color-green", "#89ca78"),
    brightYellow: readVar("--color-yellow", "#d19a66"),
    brightBlue: readVar("--color-blue", "#52adf2"),
    brightMagenta: readVar("--color-purple", "#d55fde"),
    brightCyan: readVar("--color-cyan", "#2bbac5"),
    brightWhite: isDark ? "#ffffff" : "#eeeeec",
  };
}

function resolveMonospaceFont(hostEl: HTMLElement): string {
  const docEl = hostEl.ownerDocument?.body ?? document.body;
  const computed = getComputedStyle(docEl);
  const configured = computed.getPropertyValue("--font-monospace").trim();
  if (configured.length > 0) {
    return configured;
  }
  return "Cascadia Mono, JetBrains Mono, SFMono-Regular, Consolas, Menlo, monospace";
}

function binaryStringToBytes(raw: string): Uint8Array {
  const out = new Uint8Array(raw.length);
  for (let i = 0; i < raw.length; i++) {
    out[i] = raw.charCodeAt(i) & 0xff;
  }
  return out;
}

export function XtermPane({
  sessionId,
  isActive,
  client,
  onSessionExited,
}: XtermPaneProps) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const terminalRef = useRef<Terminal | null>(null);
  const fitAddonRef = useRef<FitAddon | null>(null);
  const socketRef = useRef<ParleyPtySocket | null>(null);
  const replayingRef = useRef(true);
  const fitAndNotifyRef = useRef<(() => void) | null>(null);
  const isActiveRef = useRef(isActive);
  isActiveRef.current = isActive;

  useEffect(() => {
    const container = containerRef.current;
    if (!container) {
      return;
    }

    const terminal = new Terminal({
      cursorBlink: true,
      cursorStyle: "block",
      fontSize: 13,
      fontFamily: resolveMonospaceFont(container),
      scrollback: 10000,
      allowProposedApi: true,
      theme: resolveObsidianXtermTheme(container),
    });

    const fitAddon = new FitAddon();
    terminal.loadAddon(fitAddon);
    terminal.open(container);

    let webglAddon: WebglAddon | null = null;
    let contextLossDisposable: IDisposable | null = null;
    try {
      webglAddon = new WebglAddon();
      contextLossDisposable = webglAddon.onContextLoss(() => {
        contextLossDisposable?.dispose();
        contextLossDisposable = null;
        webglAddon?.dispose();
        webglAddon = null;
      });
      terminal.loadAddon(webglAddon);
    } catch {
      contextLossDisposable?.dispose();
      contextLossDisposable = null;
      webglAddon?.dispose();
      webglAddon = null;
      // Fall back to xterm's built-in renderer when WebGL2 is unavailable.
    }

    terminalRef.current = terminal;
    fitAddonRef.current = fitAddon;

    const dataDisposable = terminal.onData((text) => {
      socketRef.current?.sendInput(text);
    });

    const binaryDisposable = terminal.onBinary((bin) => {
      socketRef.current?.sendInput(binaryStringToBytes(bin));
    });

    let resizeTimer: NodeJS.Timeout | undefined;
    const fitAndNotify = () => {
      if (!isActiveRef.current || replayingRef.current) {
        return;
      }
      if (container.clientWidth <= 0 || container.clientHeight <= 0) {
        return;
      }
      try {
        fitAddon.fit();
        if (terminal.cols > 0 && terminal.rows > 0) {
          socketRef.current?.sendResize(terminal.cols, terminal.rows);
        }
      } catch {
        // Ignore transient layout geometry errors while pane is hidden.
      }
    };
    fitAndNotifyRef.current = fitAndNotify;

    const resizeObserver = new ResizeObserver(() => {
      clearTimeout(resizeTimer);
      resizeTimer = setTimeout(() => {
        resizeTimer = undefined;
        fitAndNotify();
      }, RESIZE_DEBOUNCE_MS);
    });
    resizeObserver.observe(container);

    const bodyEl = container.ownerDocument?.body ?? document.body;
    const themeObserver = new MutationObserver(() => {
      terminal.options.theme = resolveObsidianXtermTheme(container);
      terminal.options.fontFamily = resolveMonospaceFont(container);
    });
    themeObserver.observe(bodyEl, {
      attributes: true,
      attributeFilter: ["class", "style"],
    });

    return () => {
      clearTimeout(resizeTimer);
      themeObserver.disconnect();
      resizeObserver.disconnect();
      dataDisposable.dispose();
      binaryDisposable.dispose();
      socketRef.current?.disconnect();
      socketRef.current = null;
      fitAndNotifyRef.current = null;
      contextLossDisposable?.dispose();
      webglAddon?.dispose();
      fitAddon.dispose();
      terminal.dispose();
      terminalRef.current = null;
      fitAddonRef.current = null;
    };
  }, [sessionId]);

  useEffect(() => {
    const terminal = terminalRef.current;
    if (!terminal || !client) {
      return;
    }

    replayingRef.current = true;
    let detached = false;
    const socket = new ParleyPtySocket({
      url: client.buildPtyStreamWsUrl(sessionId, true),
      protocols: client.wsProtocols,
      handlers: {
        onReplayStart: ({ cols, rows }) => {
          terminal.resize(cols, rows);
        },
        onOutput: (bytes, consumed) => {
          terminal.write(bytes, consumed);
        },
        onReplayEnd: () => {
          // xterm parses writes asynchronously. Keep the recorded geometry until
          // the complete snapshot has been rendered, including on hidden tabs.
          terminal.write("", () => {
            if (!detached) {
              replayingRef.current = false;
              fitAndNotifyRef.current?.();
            }
          });
        },
        onExited: (exitCode) => {
          const codeLabel = exitCode !== null ? String(exitCode) : "null";
          terminal.writeln(`\r\n\x1b[90m[Process exited with code ${codeLabel}]\x1b[0m`);
          onSessionExited(sessionId, exitCode);
        },
      },
    });

    socketRef.current = socket;
    // Drain writes from the previous attachment before resetting, so replay
    // replaces the old display instead of interleaving with its queued output.
    terminal.write("", () => {
      if (!detached) {
        terminal.reset();
        socket.connect();
      }
    });

    return () => {
      detached = true;
      replayingRef.current = true;
      socket.disconnect();
      if (socketRef.current === socket) {
        socketRef.current = null;
      }
    };
  }, [sessionId, client]);

  useEffect(() => {
    if (!isActive) {
      return;
    }
    const terminal = terminalRef.current;
    if (!terminal) {
      return;
    }
    const frameId = requestAnimationFrame(() => {
      fitAndNotifyRef.current?.();
      terminal.focus();
    });
    return () => cancelAnimationFrame(frameId);
  }, [isActive]);

  const handleDragOver = (ev: DragEvent<HTMLDivElement>) => {
    ev.preventDefault();
    ev.dataTransfer.dropEffect = "copy";
  };

  const handleDrop = (ev: DragEvent<HTMLDivElement>) => {
    ev.preventDefault();
    const dropped = extractDroppedPaths(ev.dataTransfer);
    if (dropped.length === 0) {
      return;
    }
    const formatted = dropped.map(quoteShellPath).filter((s) => s.length > 0).join(" ");
    if (formatted.length > 0) {
      socketRef.current?.sendInput(`${formatted} `);
      terminalRef.current?.focus();
    }
  };

  return (
    <div
      ref={containerRef}
      className={`parley-xterm-pane${isActive ? " is-active" : " is-hidden"}`}
      onDragOver={handleDragOver}
      onDrop={handleDrop}
    />
  );
}
