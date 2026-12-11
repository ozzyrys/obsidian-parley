import { ItemView, SuggestModal, type App, type WorkspaceLeaf } from "obsidian";
import { useCallback, useEffect, useRef, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { useStore } from "zustand";
import type { ParleyDaemonClient } from "../daemon/client";
import type { PtySessionInfoDto } from "../protocol";
import type { AgentPreset } from "../settings";
import type { ParleyStore } from "../state/store";
import { XtermPane } from "./XtermPane";

export const PARLEY_TERMINAL_VIEW_TYPE = "parley-terminal-view";

export interface ParleyTerminalController {
  readonly store: ParleyStore;
  getClient(): ParleyDaemonClient | null;
  getPresets(): readonly AgentPreset[];
  getDefaultPreset(): AgentPreset;
  spawnSession(preset?: AgentPreset): Promise<PtySessionInfoDto>;
  terminateSession(sessionId: string): Promise<void>;
  reconnectDaemonAndSync(): Promise<void>;
  subscribeControllerChanges(listener: () => void): () => void;
}

export class AgentPresetSuggestModal extends SuggestModal<AgentPreset> {
  private readonly presets: readonly AgentPreset[];
  private readonly onSelect: (preset: AgentPreset) => void;

  constructor(app: App, presets: readonly AgentPreset[], onSelect: (preset: AgentPreset) => void) {
    super(app);
    this.presets = presets;
    this.onSelect = onSelect;
    this.setPlaceholder("Select an agent or shell preset to launch...");
  }

  override getSuggestions(query: string): AgentPreset[] {
    const q = query.trim().toLowerCase();
    if (!q) {
      return [...this.presets];
    }
    return this.presets.filter(
      (p) =>
        p.label.toLowerCase().includes(q) ||
        (p.command?.toLowerCase().includes(q) ?? false) ||
        p.id.toLowerCase().includes(q),
    );
  }

  override renderSuggestion(preset: AgentPreset, el: HTMLElement): void {
    el.createDiv({ text: preset.label, cls: "parley-preset-suggest-title" });
    el.createEl("small", {
      text: preset.command ?? "Default OS shell",
      cls: "parley-preset-suggest-cmd",
    });
  }

  override onChooseSuggestion(preset: AgentPreset): void {
    this.onSelect(preset);
  }
}

interface TerminalWorkspaceProps {
  readonly controller: ParleyTerminalController;
}

function TerminalWorkspace({ controller }: TerminalWorkspaceProps) {
  const connectionStatus = useStore(controller.store, (s) => s.connectionStatus);
  const connectionError = useStore(controller.store, (s) => s.connectionError);
  const ptySessions = useStore(controller.store, (s) => s.ptySessions);
  const activePtySessionId = useStore(controller.store, (s) => s.activePtySessionId);

  const [, setControllerTick] = useState(0);
  const [presetMenuOpen, setPresetMenuOpen] = useState(false);
  const [busyAction, setBusyAction] = useState(false);
  const menuRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    return controller.subscribeControllerChanges(() => {
      setControllerTick((n) => n + 1);
    });
  }, [controller]);

  useEffect(() => {
    if (!presetMenuOpen) {
      return;
    }
    const handlePointerDown = (ev: MouseEvent) => {
      const target = ev.target;
      if (menuRef.current && target instanceof Node && !menuRef.current.contains(target)) {
        setPresetMenuOpen(false);
      }
    };
    document.addEventListener("mousedown", handlePointerDown);
    return () => document.removeEventListener("mousedown", handlePointerDown);
  }, [presetMenuOpen]);

  const presets = controller.getPresets();
  const client = controller.getClient();

  const handleSpawnPreset = useCallback(
    async (preset: AgentPreset) => {
      setPresetMenuOpen(false);
      setBusyAction(true);
      try {
        await controller.spawnSession(preset);
      } finally {
        setBusyAction(false);
      }
    },
    [controller],
  );

  const handleReconnect = useCallback(async () => {
    setBusyAction(true);
    try {
      await controller.reconnectDaemonAndSync();
    } finally {
      setBusyAction(false);
    }
  }, [controller]);

  const handleCloseTab = useCallback(
    async (sessionId: string) => {
      await controller.terminateSession(sessionId);
    },
    [controller],
  );

  const handleSessionExited = useCallback(
    (sessionId: string, exitCode: number | null) => {
      controller.store.getState().markPtySessionExited(sessionId, exitCode);
    },
    [controller],
  );

  const daemonStatusLabel =
    connectionStatus === "connected"
      ? "Daemon connected"
      : connectionStatus === "connecting"
        ? "Connecting to Parley daemon..."
        : `Daemon ${connectionStatus}${connectionError ? `: ${connectionError}` : ""}`;

  return (
    <div className="parley-terminal-workspace">
      <div className="parley-terminal-header">
        <div className="parley-terminal-title-group">
          <span
            className={`parley-daemon-dot is-${connectionStatus}`}
            title={daemonStatusLabel}
            aria-label={daemonStatusLabel}
          />
          <span className="parley-terminal-title">Parley Terminal</span>
        </div>

        <div className="parley-terminal-actions">
          <div className="parley-preset-dropdown" ref={menuRef}>
            <button
              type="button"
              className="parley-btn parley-btn-new-tab"
              disabled={busyAction}
              onClick={() => setPresetMenuOpen((open) => !open)}
              title="Launch a new CLI agent or shell tab"
            >
              + New Agent Tab
            </button>
            {presetMenuOpen && (
              <div className="parley-preset-menu" role="menu">
                {presets.map((preset) => (
                  <button
                    key={preset.id}
                    type="button"
                    role="menuitem"
                    className="parley-preset-menu-item"
                    onClick={() => void handleSpawnPreset(preset)}
                  >
                    <span className="parley-preset-menu-label">{preset.label}</span>
                    <span className="parley-preset-menu-cmd">{preset.command ?? "shell"}</span>
                  </button>
                ))}
              </div>
            )}
          </div>

          <button
            type="button"
            className="parley-btn parley-btn-reconnect"
            disabled={busyAction}
            onClick={() => void handleReconnect()}
            title="Reconnect to Parley daemon and resync sessions"
          >
            Reconnect
          </button>
        </div>
      </div>

      <div className="parley-terminal-tabbar" role="tablist" aria-label="Parley agent terminals">
        <div className="parley-terminal-tabs">
          {ptySessions.map((session) => {
            const isActive = session.session_id === activePtySessionId;
            const statusClass = session.is_running ? "is-running" : "is-exited";
            const statusLabel = session.is_running
              ? "Running"
              : `Exited (${session.exit_code ?? "null"})`;
            return (
              <div
                key={session.session_id}
                role="tab"
                aria-selected={isActive}
                tabIndex={0}
                className={`parley-terminal-tab${isActive ? " is-active" : ""}`}
                title={`${session.label} — ${statusLabel}`}
                onClick={() => controller.store.getState().setActivePtySession(session.session_id)}
                onKeyDown={(ev) => {
                  if (ev.key === "Enter" || ev.key === " ") {
                    ev.preventDefault();
                    controller.store.getState().setActivePtySession(session.session_id);
                  }
                }}
              >
                <span className={`parley-status-dot ${statusClass}`} aria-label={statusLabel} />
                <span className="parley-terminal-tab-label">{session.label}</span>
                {!session.is_running && (
                  <span className="parley-terminal-exit-badge">
                    {session.exit_code !== null ? `exit ${session.exit_code}` : "exited"}
                  </span>
                )}
                <button
                  type="button"
                  className="parley-terminal-tab-close clickable-icon"
                  aria-label={`Close and terminate ${session.label}`}
                  title="Close and terminate session"
                  onClick={(ev) => {
                    ev.stopPropagation();
                    void handleCloseTab(session.session_id);
                  }}
                >
                  ×
                </button>
              </div>
            );
          })}
        </div>
      </div>

      {connectionStatus !== "connected" && (
        <div className={`parley-connection-banner is-${connectionStatus}`}>
          <span>
            {connectionStatus === "connecting"
              ? "Connecting to Parley daemon..."
              : `Daemon ${connectionStatus}${connectionError ? `: ${connectionError}` : ""}`}
          </span>
          <button
            type="button"
            className="parley-btn"
            disabled={busyAction}
            onClick={() => void handleReconnect()}
          >
            Retry
          </button>
        </div>
      )}

      <div className="parley-terminal-stage">
        {ptySessions.length === 0 ? (
          <div className="parley-terminal-empty">
            <p>No active terminal sessions in this vault.</p>
            <div className="parley-terminal-empty-presets">
              {presets.map((preset) => (
                <button
                  key={preset.id}
                  type="button"
                  className="parley-btn"
                  disabled={busyAction}
                  onClick={() => void handleSpawnPreset(preset)}
                >
                  + {preset.label}
                </button>
              ))}
            </div>
          </div>
        ) : (
          ptySessions.map((session) => (
            <XtermPane
              key={session.session_id}
              sessionId={session.session_id}
              isActive={session.session_id === activePtySessionId}
              isRunning={session.is_running}
              client={client}
              onSessionExited={handleSessionExited}
            />
          ))
        )}
      </div>
    </div>
  );
}

export class ParleyTerminalView extends ItemView {
  private reactRoot: Root | null = null;
  private readonly controller: ParleyTerminalController;

  constructor(leaf: WorkspaceLeaf, controller: ParleyTerminalController) {
    super(leaf);
    this.controller = controller;
  }

  override getViewType(): string {
    return PARLEY_TERMINAL_VIEW_TYPE;
  }

  override getDisplayText(): string {
    return "Parley Terminal";
  }

  override getIcon(): string {
    return "terminal";
  }

  override async onOpen(): Promise<void> {
    const container = this.contentEl;
    container.empty();
    container.addClass("parley-terminal-view-content");
    const mountEl = container.createDiv({ cls: "parley-terminal-root" });
    this.reactRoot = createRoot(mountEl);
    this.reactRoot.render(<TerminalWorkspace controller={this.controller} />);
  }

  override async onClose(): Promise<void> {
    this.reactRoot?.unmount();
    this.reactRoot = null;
  }
}
