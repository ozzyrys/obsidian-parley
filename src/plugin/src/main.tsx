import type { EditorView } from "@codemirror/view";
import {
  FileSystemAdapter,
  ItemView,
  Notice,
  Plugin,
  TFile,
  type Editor,
  type MarkdownFileInfo,
  MarkdownView,
  type WorkspaceLeaf,
} from "obsidian";
import { createRoot, type Root } from "react-dom/client";
import { ParleyDaemonClient, resolveVaultAppDataRoot } from "./daemon/client";
import { ParleyEventSocket } from "./daemon/events";
import type {
  CommentThread,
  DomainEventEnvelopeDto,
  MarkdownTextAnchor,
  PtySessionInfoDto,
  ThreadAnchor,
  ThreadSummaryDto,
} from "./protocol";
import { detectAgentPresets, type AgentDetectionResult } from "./agentDetection";
import {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  ParleySettingTab,
  getEnabledPresets,
  mergeParleySettings,
  resolveDaemonBinaryPath,
  type AgentPreset,
  type ParleyPluginSettings,
} from "./settings";
import {
  createParleyStore,
  type ParleyStore,
  type SidebarScope,
  type StatusFilter,
  type SortOrder,
} from "./state/store";
import {
  acceptThreadSuggestion,
  rejectThreadSuggestion,
  SuggestionConflictError,
  type OpenEditorHandle,
} from "./anchors/acceptSuggestion";
import { buildMarkdownAnchorFromDoc } from "./anchors/utf16Offsets";
import { createParleyCm6Extension, setParleyEditorThreads, setParleyInlineThread } from "./anchors/cm6Extension";
import {
  AgentPresetSuggestModal,
  PARLEY_TERMINAL_VIEW_TYPE,
  ParleyTerminalView,
  type ParleyTerminalController,
} from "./terminal/TerminalView";
import { SESSION_POLL_INTERVAL_MS } from "./ui/agentActivity";
import {
  ThreadsSidebar,
  type BatchTarget,
  type ParleyThreadsController,
} from "./ui/ThreadsSidebar";
import { resolveAutoSendTarget } from "./ui/SendTargetControl";
import { ImageRegionOverlay } from "./ui/ImageRegionOverlay";
import { IMAGE_REGION_SELECT_ICON_SVG } from "./ui/icons";
import {
  IMAGE_OVERLAY_RETRY_DELAY_MS,
  isImageFilePath,
  shouldRetryImageOverlaySync,
} from "./anchors/imageRegion";

export const PARLEY_THREADS_VIEW_TYPE = "parley-threads-view";
export { PARLEY_TERMINAL_VIEW_TYPE };

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

class ParleyThreadsView extends ItemView {
  private reactRoot: Root | null = null;
  private readonly controller: ParleyThreadsController;

  constructor(leaf: WorkspaceLeaf, controller: ParleyThreadsController) {
    super(leaf);
    this.controller = controller;
  }

  override getViewType(): string {
    return PARLEY_THREADS_VIEW_TYPE;
  }

  override getDisplayText(): string {
    return "Parley Threads";
  }

  override getIcon(): string {
    return "message-square";
  }

  override async onOpen(): Promise<void> {
    const container = this.contentEl;
    container.empty();
    const mountEl = container.createDiv({ cls: "parley-sidebar-root" });
    this.reactRoot = createRoot(mountEl);
    this.reactRoot.render(<ThreadsSidebar controller={this.controller} />);
  }

  override async onClose(): Promise<void> {
    this.reactRoot?.unmount();
    this.reactRoot = null;
  }
}

export default class ParleyPlugin extends Plugin implements ParleyTerminalController, ParleyThreadsController {
  readonly store: ParleyStore = createParleyStore();

  private currentSettings: ParleyPluginSettings = DEFAULT_PARLEY_SETTINGS;
  private agentDetection: Record<string, AgentDetectionResult> = {};
  private daemonClient: ParleyDaemonClient | null = null;
  private eventSocket: ParleyEventSocket | null = null;
  private readonly controllerListeners = new Set<() => void>();
  private bootPromise: Promise<void> | null = null;
  private connectionGeneration = 0;
  private sessionRevision = 0;
  private refreshPromise: Promise<void> | null = null;
  private unloaded = false;
  /** Live CM6 EditorViews per vault file path (split views may hold several). */
  private readonly cm6Views = new Map<string, EditorView[]>();
  /** Last markdown file the user had open; survives sidebar focus stealing. */
  private lastMarkdownFilePath: string | null = null;
  /** instance_id from the last hello; distinguishes daemon restart from a transient blip (BUG-13). */
  private lastDaemonInstanceId: string | null = null;
  /** In-flight markThreadRead requests, keyed by thread id (MIN-PLG-9). */
  private readonly inFlightReads = new Set<string>();
  /** Coalesces the duplicate per-file fetch Obsidian's double events cause (NIT-PLG-3). */
  private activeFileFetch: { readonly path: string; readonly promise: Promise<void> } | null = null;
  /** Serializes escalation handlers so overlapping reconnect failures cannot double-spawn (slice-6 P3). */
  private escalationInFlight = false;
  /** Polls PTY sessions while pending_agent threads exist, driving the agent-activity indicator. */
  private activityPollTimer: NodeJS.Timeout | null = null;
  /** Bumped whenever polling starts/stops so in-flight poll callbacks can self-retire. */
  private activityPollGeneration = 0;
  /** Unsubscribes the store watcher that drives agent-activity polling (set in onload). */
  private activityPollUnsubscribe: (() => void) | null = null;
  /** Unsubscribes the store watcher that keeps the image view-header toggle's active state in sync. */
  private imageSelectModeUnsubscribe: (() => void) | null = null;
  /** React root for the image-region overlay (raw image leaves only; transient). */
  private imageOverlayRoot: Root | null = null;
  private imageOverlayEl: HTMLElement | null = null;
  /** Bounded retry while an image leaf's <img> has not mounted yet (finding: overlay never mounts). */
  private imageOverlayRetryTimer: number | null = null;
  private imageOverlayRetriesUsed = 0;

  getClient(): ParleyDaemonClient | null {
    return this.daemonClient;
  }

  getPresets(): readonly AgentPreset[] {
    return getEnabledPresets(this.currentSettings.agentPresets);
  }

  getDefaultPreset(): AgentPreset {
    const enabled = getEnabledPresets(this.currentSettings.agentPresets);
    const match = enabled.find(
      (p) => p.id === this.currentSettings.defaultPresetId,
    );
    return (
      match ??
      enabled[0] ??
      this.currentSettings.agentPresets.find((p) => p.id === "shell") ??
      BUILTIN_AGENT_PRESETS[0]!
    );
  }

  subscribeControllerChanges(listener: () => void): () => void {
    this.controllerListeners.add(listener);
    return () => {
      this.controllerListeners.delete(listener);
    };
  }

  override async onload(): Promise<void> {
    this.unloaded = false;
    await this.loadPluginSettings();

    this.registerView(
      PARLEY_THREADS_VIEW_TYPE,
      (leaf) => new ParleyThreadsView(leaf, this),
    );
    this.registerView(
      PARLEY_TERMINAL_VIEW_TYPE,
      (leaf) => new ParleyTerminalView(leaf, this),
    );

    this.addSettingTab(
      new ParleySettingTab(this.app, this, {
        getSettings: () => this.currentSettings,
        updateSettings: async (next) => {
          await this.applySettingsUpdate(next);
        },
        getAgentDetection: () => this.agentDetection,
        redetectAgents: () => this.refreshAgentDetection(),
        reconnectDaemon: async () => {
          await this.reconnectDaemonAndSync();
        },
        detectDaemonBinaryPath: () => this.detectDaemonBinaryPath(),
        getSkillStatus: async () => {
          const client = this.daemonClient;
          const vaultId = this.store.getState().vaultId;
          if (!client || !vaultId) {
            return null;
          }
          return client.getSkillStatus(vaultId);
        },
        installSkills: async () => {
          await this.ensureConnectedAndSynced();
          const client = this.daemonClient;
          const vaultId = this.store.getState().vaultId;
          if (!client || !vaultId) {
            throw new Error("Parley daemon is not connected.");
          }
          return client.installSkills(vaultId);
        },
        removeSkills: async () => {
          await this.ensureConnectedAndSynced();
          const client = this.daemonClient;
          const vaultId = this.store.getState().vaultId;
          if (!client || !vaultId) {
            throw new Error("Parley daemon is not connected.");
          }
          return client.removeSkills(vaultId);
        },
      }),
    );

    this.addRibbonIcon("message-square", "Open Parley Threads", () => {
      void this.activateThreadsView();
    });

    this.addRibbonIcon("terminal", "Open Parley Terminal", () => {
      void this.activateTerminalView();
    });

    this.addCommand({
      id: "open-threads-panel",
      name: "Open threads panel",
      callback: () => {
        void this.activateThreadsView();
      },
    });

    this.addCommand({
      id: "open-terminal",
      name: "Open terminal",
      callback: () => {
        void this.activateTerminalView();
      },
    });

    this.addCommand({
      id: "new-agent-terminal",
      name: "New agent terminal...",
      callback: () => {
        new AgentPresetSuggestModal(this.app, this.getPresets(), (preset) => {
          void this.openAndSpawnPreset(preset);
        }).open();
      },
    });

    this.addCommand({
      id: "send-selection-to-terminal",
      name: "Send selection to active terminal",
      editorCallback: (editor: Editor, ctx: MarkdownView | MarkdownFileInfo) => {
        void this.sendSelectionToActiveTerminal(editor, ctx).catch((err) => {
          new Notice(`Send to terminal failed: ${this.errorMessage(err)}`);
        });
      },
    });

    const cm6 = createParleyCm6Extension({
      onSelectThread: (threadId) => {
        this.store.getState().setSelectedThread(threadId);
      },
      onAcceptSuggestion: (filePath, thread) => {
        void this.acceptSuggestion(filePath, thread).catch((err) => {
          new Notice(`Accept failed: ${this.errorMessage(err)}`);
        });
      },
      onRejectSuggestion: (filePath, thread) => {
        void this.rejectSuggestion(filePath, thread).catch((err) => {
          new Notice(`Reject failed: ${this.errorMessage(err)}`);
        });
      },
      onBufferChanged: (filePath, docText) => {
        void this.reconcileBufferFromEditor(filePath, docText);
      },
      onAddCommentFromSelection: (filePath, docText, from, to) => {
        this.openCommentForRange(filePath, docText, from, to, true);
      },
      inlineCardController: this,
      onEditorAttached: (filePath, cm6View) => {
        if (filePath === null) {
          return;
        }
        const views = this.cm6Views.get(filePath) ?? [];
        if (!views.includes(cm6View)) {
          views.push(cm6View);
        }
        this.cm6Views.set(filePath, views);
      },
      onEditorDetached: (filePath, cm6View) => {
        if (filePath === null) {
          return;
        }
        const views = this.cm6Views.get(filePath);
        if (!views) {
          return;
        }
        const idx = views.indexOf(cm6View);
        if (idx >= 0) {
          views.splice(idx, 1);
        }
        if (views.length === 0) {
          this.cm6Views.delete(filePath);
        } else {
          this.cm6Views.set(filePath, views);
        }
      },
    });
    this.registerEditorExtension(cm6.extension);

    this.addCommand({
      id: "add-comment-on-selection",
      name: "Add comment on selection",
      editorCallback: (editor, ctx) => {
        void this.openCommentForActiveSelection(editor, ctx, true);
      },
    });

    this.addCommand({
      id: "add-file-comment",
      name: "Add file comment",
      editorCallback: (_editor, ctx) => {
        void this.openFileCommentForActiveNote(ctx);
      },
    });

    this.addCommand({
      id: "send-review-batch",
      name: "Send review batch to agent",
      callback: () => {
        void this.activateThreadsView();
      },
    });

    this.registerEvent(
      this.app.workspace.on("editor-menu", (menu) => {
        menu.addItem((item) =>
          item
            .setTitle("Add Parley comment")
            .setIcon("message-square")
            .onClick(() => void this.openCommentForActiveSelection(undefined, undefined, true)),
        );
      }),
    );

    const handleActiveFileChanged = () => {
      void this.onActiveFileChanged();
    };
    this.registerEvent(this.app.workspace.on("file-open", handleActiveFileChanged));
    this.registerEvent(this.app.workspace.on("active-leaf-change", handleActiveFileChanged));
    this.registerEvent(
      this.app.workspace.on("layout-change", () => {
        this.syncFileNoteButtons();
        this.syncImageSelectButtons();
        this.syncImageOverlay();
      }),
    );
    this.app.workspace.onLayoutReady?.(() => {
      this.syncFileNoteButtons();
      this.syncImageSelectButtons();
      this.syncImageOverlay();
    });
    this.syncFileNoteButtons();
    this.syncImageSelectButtons();
    this.syncImageOverlay();
    this.registerEvent(
      this.app.vault.on("rename", (file, oldPath) => {
        void this.onFileRenamed(file.path, oldPath);
      }),
    );

    // Agent-activity liveness: keep PTY session freshness updated while any
    // thread is pending_agent so the "agent is working…" indicator stays honest.
    this.activityPollUnsubscribe = this.store.subscribe(() => {
      this.syncAgentActivityPolling();
    });
    this.syncAgentActivityPolling();
    // Selecting a resolved image-region thread in the sidebar reveals its
    // region on the image: jump to the file (tab-aware) and let the overlay
    // draw the rect only while that thread stays selected.
    let prevRevealSelection: string | null = null;
    this.store.subscribe((state) => {
      const selected = state.selectedThreadId;
      if (selected === prevRevealSelection) {
        return;
      }
      prevRevealSelection = selected;
      if (selected === null) {
        return;
      }
      const summary = state.vaultThreadSummaries.find((s) => s.thread.id === selected);
      if (
        summary === undefined ||
        summary.thread.status !== "resolved" ||
        summary.thread.anchor.kind !== "image_region"
      ) {
        return;
      }
      void this.jumpToThread(summary.file_path, summary.thread);
    });
    // Image view-header toggle: mirror imageSelectionMode into aria-pressed/
    // is-active/title without waiting for a leaf event (the click itself only
    // changes the store).
    this.imageSelectModeUnsubscribe = this.store.subscribe((state, prev) => {
      if (state.imageSelectionMode !== prev.imageSelectionMode) {
        this.syncImageSelectButtons();
      }
    });
    void this.ensureConnectedAndSynced().catch(() => {
      // Connection failure is surfaced in store.connectionStatus / connectionError banner.
    });
  }

  override onunload(): void {
    this.unloaded = true;
    this.connectionGeneration += 1;
    if (typeof document !== "undefined") {
      for (const el of document.querySelectorAll(
        "[data-parley-add-file-note], [data-parley-image-select]",
      )) {
        el.remove();
      }
      document.body.style.removeProperty("--parley-thread-font-size");
      this.unmountImageOverlay();
    }
    // Cleanly detach WebSockets WITHOUT terminating `parley serve` so running PTY sessions survive reloads.
    this.eventSocket?.stop();
    this.eventSocket = null;
    this.daemonClient = null;
    this.controllerListeners.clear();
    if (this.activityPollTimer !== null) {
      clearInterval(this.activityPollTimer);
      this.activityPollTimer = null;
    }
    this.activityPollGeneration += 1;
    this.activityPollUnsubscribe?.();
    this.activityPollUnsubscribe = null;
    this.imageSelectModeUnsubscribe?.();
    this.imageSelectModeUnsubscribe = null;
  }

  async spawnSession(preset?: AgentPreset): Promise<PtySessionInfoDto> {
    await this.ensureConnectedAndSynced();
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      throw new Error("Parley daemon is not connected.");
    }

    const chosen = preset ?? this.getDefaultPreset();
    try {
      const created = await client.createPtySession({
        vault_id: vaultId,
        command: chosen.command,
        label: chosen.label,
        columns: 80,
        rows: 24,
      });
      if (!this.unloaded && this.daemonClient === client) {
        this.sessionRevision += 1;
        this.store.getState().upsertPtySession(created, true);
      }
      return created;
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      new Notice(`Failed to start terminal '${chosen.label}': ${msg}`);
      throw err;
    }
  }

  async terminateSession(sessionId: string): Promise<void> {
    const client = this.daemonClient;
    if (client) {
      try {
        await client.terminatePtySession(sessionId);
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        if (!msg.includes("(404)")) {
          new Notice(`Failed to terminate terminal session: ${msg}`);
          return;
        }
      }
    }
    if (!this.unloaded && this.daemonClient === client) {
      this.sessionRevision += 1;
      this.store.getState().removePtySession(sessionId);
    }
  }

  async reconnectDaemonAndSync(): Promise<void> {
    this.connectionGeneration += 1;
    this.eventSocket?.stop();
    this.eventSocket = null;
    this.daemonClient = null;
    this.bootPromise = null;
    this.refreshPromise = null;
    this.store.getState().setConnectionStatus("connecting");
    this.notifyControllerListeners();
    await this.ensureConnectedAndSynced();
  }

  detectDaemonBinaryPath(): string {
    const vaultBasePath = this.getVaultBasePath();
    return resolveDaemonBinaryPath({
      configuredPath: this.currentSettings.daemonBinaryPath,
      vaultBasePath,
    });
  }

  private async ensureConnectedAndSynced(): Promise<void> {
    if (this.bootPromise) {
      const generation = this.connectionGeneration;
      await this.bootPromise;
      if (!this.unloaded && generation !== this.connectionGeneration) {
        await this.ensureConnectedAndSynced();
      }
      return;
    }
    if (this.daemonClient && this.store.getState().connected) {
      return;
    }
    const generation = ++this.connectionGeneration;
    this.refreshPromise = null;
    const task = this.connectDaemonInternal(generation);
    this.bootPromise = task;
    try {
      await task;
    } finally {
      if (this.bootPromise === task) {
        this.bootPromise = null;
      }
    }
    if (!this.unloaded && generation !== this.connectionGeneration) {
      await this.ensureConnectedAndSynced();
    }
  }

  private async connectDaemonInternal(generation: number): Promise<void> {
    const isCurrent = () => !this.unloaded && generation === this.connectionGeneration;
    const vaultBasePath = this.getVaultBasePath();
    if (!vaultBasePath) {
      this.store.getState().setConnectionStatus("error", "Vault does not use local filesystem.");
      return;
    }

    this.store.getState().setConnectionStatus("connecting");

    try {
      const binaryPath = this.detectDaemonBinaryPath();
      const client = await ParleyDaemonClient.ensureRunning({
        binaryPath,
        appDataRoot: resolveVaultAppDataRoot(vaultBasePath),
        lifecycle: this.currentSettings.daemonLifecycle,
      });
      if (!isCurrent()) {
        return;
      }

      const registration = await client.registerVault(vaultBasePath);
      if (!isCurrent()) {
        return;
      }

      const vaultId = registration.vault_id;
      const sessions = await client.listPtySessions(vaultId);
      if (!isCurrent()) {
        return;
      }

      this.store.getState().setPtySessions(sessions);
      this.daemonClient = client;
      this.store.getState().setConnection(true, vaultId);
      this.startEventStream(client, vaultId, generation);
      this.notifyControllerListeners();

      // Vault is the default sidebar scope, but the store starts empty (threads
      // load lazily per file); pull a vault-wide snapshot so the default view
      // is populated on a fresh boot. Calls the client directly — going through
      // requireClient() would re-enter ensureConnectedAndSynced, which awaits
      // this still-in-flight connect (deadlock). Silent failure: the next
      // event, reconnect, gap resync, or manual Refresh retries.
      if (this.store.getState().sidebarScope === "vault") {
        try {
          const bootSummaries = await client.listThreads(vaultId, { status: "all" });
          if (isCurrent()) {
            this.applyVaultThreadSnapshot(bootSummaries);
            const activeFilePath = this.store.getState().activeFilePath;
            if (activeFilePath !== null) {
              this.pushEditorThreadsForFile(activeFilePath);
            }
          }
        } catch {
          // Boot-time sync is non-fatal; Refresh or a later resync retries.
        }
      }
    } catch (err) {
      if (!isCurrent()) {
        return;
      }
      const msg = err instanceof Error ? err.message : String(err);
      this.store.getState().setConnectionStatus("error", msg);
      this.notifyControllerListeners();
      throw err;
    }
  }

  private startEventStream(client: ParleyDaemonClient, vaultId: string, generation: number): void {
    this.eventSocket?.stop();
    const isCurrent = () =>
      !this.unloaded && generation === this.connectionGeneration && this.daemonClient === client;
    const socket = new ParleyEventSocket({
      initialSinceSeq: this.store.getState().lastEventSeq,
      initialInstanceId: this.lastDaemonInstanceId,
      expectedVaultId: vaultId,
      buildUrl: (sinceSeq) => client.buildEventsWsUrl(vaultId, sinceSeq, this.currentSettings.daemonLifecycle),
      getProtocols: () => client.wsProtocols,
      onConnectionChange: (connected) => {
        if (!isCurrent()) {
          return;
        }
        if (connected) {
          this.store.getState().setConnection(true, vaultId);
          void this.refreshPtySessions(client, vaultId, generation);
        } else {
          this.store.getState().setConnectionStatus("disconnected");
        }
      },
      onEvent: (envelope) => {
        if (!isCurrent()) {
          return;
        }
        void this.handleDomainEvent(client, vaultId, generation, envelope);
      },
      onCursorChange: (seq) => {
        if (isCurrent()) {
          this.store.getState().setLastEventSeq(seq);
        }
      },
      onPtySessionChanged: (payload) => {
        if (!isCurrent()) {
          return;
        }
        this.sessionRevision += 1;
        const updatedKnown = this.store.getState().applyPtySessionChanged(payload);
        if (!updatedKnown) {
          void this.refreshPtySessions(client, vaultId, generation);
        }
      },
      onInstanceId: (instanceId) => {
        this.lastDaemonInstanceId = instanceId;
      },
      onSeqGap: () => {
        void this.resyncVaultThreadsAfterGap(client, generation);
      },
      onReconnectEscalate: () => {
        void this.escalateEventSocketReconnect(client, generation);
      },
    });
    this.eventSocket = socket;
    socket.start();
  }

  /**
   * BUG-13/MIN-PLG-2: a seq gap means events were missed between the last
   * processed seq and the received one. The socket already advanced the cursor;
   * pull an authoritative vault snapshot so the store cannot silently drop the
   * gap window.
   */
  private async resyncVaultThreadsAfterGap(
    client: ParleyDaemonClient,
    generation: number,
  ): Promise<void> {
    const isCurrent = () =>
      !this.unloaded && generation === this.connectionGeneration && this.daemonClient === client;
    if (!isCurrent()) {
      return;
    }
    const vaultId = this.store.getState().vaultId;
    if (!vaultId) {
      return;
    }
    try {
      const summaries = await client.listThreads(vaultId, { status: "all" });
      if (!isCurrent()) {
        return;
      }
      this.applyVaultThreadSnapshot(summaries);
    } catch {
      // The next event, reconnect, or manual refresh retries the resync.
    }
  }

  /**
   * BUG-13: N consecutive event-socket reconnect failures. Mirrors the CLI's
   * RefreshEndpointAsync — re-resolve runtime.json via the ensure-running path.
   * Same endpoint ⇒ transient unreachability: keep retrying it. Different
   * endpoint ⇒ the daemon restarted (new port/token): rebuild client + socket;
   * the new socket's hello carries the fresh instance_id, which resets the seq
   * cursor and replays the new ring from the start.
   */
  private async escalateEventSocketReconnect(
    client: ParleyDaemonClient,
    generation: number,
  ): Promise<void> {
    const isCurrent = () =>
      !this.unloaded && generation === this.connectionGeneration && this.daemonClient === client;
    if (!isCurrent()) {
      return;
    }
    // Slice-6 P3: noteConnectFailure resets its counter when it fires, so
    // escalation can re-fire every 3 failures — faster than one async handler
    // (ensureRunning spawn + health wait) completes. Without this guard two
    // runs overlap and reconnectDaemonAndSync's bootPromise = null clobbers
    // the first run's task reference.
    if (this.escalationInFlight) {
      return;
    }
    this.escalationInFlight = true;

    try {
      let refreshed: ParleyDaemonClient;
      try {
        const escalationVaultBasePath = this.getVaultBasePath();
        refreshed = await ParleyDaemonClient.ensureRunning({
          binaryPath: this.detectDaemonBinaryPath(),
          lifecycle: this.currentSettings.daemonLifecycle,
          ...(escalationVaultBasePath !== null && {
            appDataRoot: resolveVaultAppDataRoot(escalationVaultBasePath),
          }),
        });
      } catch {
        // Daemon unreachable and not startable: the socket keeps retrying.
        return;
      }
      if (!isCurrent()) {
        return;
      }

      const sameEndpoint =
        refreshed.runtimeInfo.port === client.runtimeInfo.port &&
        refreshed.runtimeInfo.token === client.runtimeInfo.token;
      if (sameEndpoint) {
        // Transient unreachability on the same endpoint: keep retrying it.
        return;
      }

      // reconnectDaemonAndSync bumps the generation, retiring this socket's
      // callbacks; a failure already set the error status in connectDaemonInternal.
      await this.reconnectDaemonAndSync().catch(() => {});
    } finally {
      this.escalationInFlight = false;
    }
  }

  /** Replaces summaries AND the per-file cache from a vault-wide snapshot. */
  private applyVaultThreadSnapshot(summaries: readonly ThreadSummaryDto[]): void {
    const state = this.store.getState();
    state.setVaultThreadSummaries(summaries);
    const byFile: Record<string, CommentThread[]> = {};
    for (const summary of summaries) {
      (byFile[summary.file_path] ??= []).push(summary.thread);
    }
    state.replaceThreadsByFile(byFile);
  }

  private async refreshPtySessions(
    client: ParleyDaemonClient,
    vaultId: string,
    generation: number,
  ): Promise<void> {
    if (this.refreshPromise) {
      return this.refreshPromise;
    }
    const task = (async () => {
      try {
        while (true) {
          const revision = this.sessionRevision;
          const previousSessions = this.store.getState().ptySessions;
          const sessions = await client.listPtySessions(vaultId);
          if (this.unloaded || generation !== this.connectionGeneration || this.daemonClient !== client) {
            return;
          }
          if (revision !== this.sessionRevision || previousSessions !== this.store.getState().ptySessions) {
            continue;
          }
          this.store.getState().setPtySessions(sessions);
          return;
        }
      } catch {
        // A later event or reconnect can request another sync.
      }
    })();
    this.refreshPromise = task;
    try {
      await task;
    } finally {
      if (this.refreshPromise === task) {
        this.refreshPromise = null;
      }
    }
  }

  /**
   * Starts/stops the agent-activity poll based on whether any vault thread
   * summary is pending_agent. Polling doubles as the indicator's re-render
   * tick: each upsert installs a fresh session object, so age-based
   * working/stale transitions surface within one interval.
   */
  private syncAgentActivityPolling(): void {
    const hasPending = this.store
      .getState()
      .vaultThreadSummaries.some((s) => s.thread.pending_state === "pending_agent");
    if (hasPending && this.activityPollTimer === null) {
      this.activityPollGeneration += 1;
      const generation = this.activityPollGeneration;
      // Immediate refresh when polling starts, then every interval.
      void this.pollAgentActivity(generation);
      this.activityPollTimer = setInterval(() => {
        void this.pollAgentActivity(generation);
      }, SESSION_POLL_INTERVAL_MS);
    } else if (!hasPending && this.activityPollTimer !== null) {
      clearInterval(this.activityPollTimer);
      this.activityPollTimer = null;
      this.activityPollGeneration += 1;
    }
  }

  private async pollAgentActivity(generation: number): Promise<void> {
    if (this.unloaded || generation !== this.activityPollGeneration) {
      return;
    }
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      return;
    }
    try {
      const sessions = await client.listPtySessions(vaultId);
      if (
        this.unloaded ||
        generation !== this.activityPollGeneration ||
        this.daemonClient !== client
      ) {
        return;
      }
      const state = this.store.getState();
      for (const session of sessions) {
        state.refreshPtySession(session);
      }
    } catch {
      // Transient failure; the next tick retries.
    }
  }

  private async openAndSpawnPreset(preset: AgentPreset): Promise<void> {
    await this.activateTerminalView();
    try {
      await this.spawnSession(preset);
    } catch {
      // Notice already displayed by spawnSession.
    }
  }

  private async sendSelectionToActiveTerminal(
    editor: Editor,
    ctx: MarkdownView | MarkdownFileInfo,
  ): Promise<void> {
    const selection = editor.getSelection();
    if (!selection || selection.trim().length === 0) {
      new Notice("Select text in the editor first.");
      return;
    }

    await this.activateTerminalView();
    await this.ensureConnectedAndSynced();

    let activeId = this.store.getState().activePtySessionId;
    const activeSession = this.store
      .getState()
      .ptySessions.find((s) => s.session_id === activeId && s.is_running);

    if (!activeSession) {
      try {
        const spawned = await this.spawnSession();
        activeId = spawned.session_id;
      } catch {
        // spawnSession already surfaced a Notice; don't double-report (MIN-PLG-3).
        return;
      }
    }

    // Re-read after the spawn/connect awaits: ensureConnectedAndSynced and
    // spawnSession can swap the installed client (MIN-PLG-3).
    const client = this.daemonClient;
    if (!client || !activeId) {
      return;
    }

    const filePrefix = ctx.file ? `[${ctx.file.path}]\n` : "";
    await client.injectPtyPrompt(
      activeId,
      `${filePrefix}${selection}`,
      this.currentSettings.autoSubmitBatch,
    );
  }

  // ------------------------------------------------------------------
  // ParleyThreadsController implementation (S7/S8)
  // ------------------------------------------------------------------

  getDefaultAutoSubmit(): boolean {
    return this.currentSettings.autoSubmitBatch;
  }

  openCommentForRange(
    filePath: string,
    docText: string,
    from: number,
    to: number,
    openInline = true,
  ): void {
    const selectionText = docText.slice(from, to);
    if (selectionText.trim().length === 0) {
      new Notice("Select text in the editor first.");
      return;
    }

    let anchor: MarkdownTextAnchor;
    try {
      anchor = buildMarkdownAnchorFromDoc(docText, from, to);
    } catch (err) {
      new Notice(`Cannot anchor selection: ${this.errorMessage(err)}`);
      return;
    }

    this.store.getState().setPendingNewThread({
      filePath,
      anchor,
      quote: selectionText,
      location: openInline ? "inline" : "sidebar",
    });
    this.pushEditorThreadsForFile(filePath);
  }

  openCommentForActiveSelection(
    editor?: Editor,
    ctx?: MarkdownView | MarkdownFileInfo,
    openInline = false,
  ): void {
    const activeView = this.app.workspace.getActiveViewOfType(MarkdownView);
    let ed = editor ?? activeView?.editor;
    let file = (ctx && "file" in ctx ? ctx.file : null) ?? activeView?.file;

    // Clicking a sidebar button moves the active leaf off the editor, so fall
    // back to the last markdown file's still-open view.
    if ((!ed || !file) && this.lastMarkdownFilePath !== null) {
      const fallbackPath = this.lastMarkdownFilePath;
      for (const leaf of this.app.workspace.getLeavesOfType("markdown")) {
        const view = leaf.view;
        if (view instanceof MarkdownView && view.file?.path === fallbackPath) {
          ed ??= view.editor;
          file ??= view.file;
          break;
        }
      }
    }

    if (!ed || !file) {
      new Notice("Open a markdown note first.");
      return;
    }
    const selectionText = ed.getSelection();
    if (selectionText.trim().length === 0) {
      new Notice("Select text in the editor first.");
      return;
    }

    const anchor = this.buildAnchorFromEditor(ed);
    if (!anchor) {
      return;
    }

    // No daemon call on trigger: the composer collects the first message and
    // creates the thread only when saved. Editor-local triggers (context menu,
    // command palette) show the composer inline at the anchor; the sidebar
    // button shows it in the thread list instead.
    this.store.getState().setPendingNewThread({
      filePath: file.path,
      anchor,
      quote: selectionText,
      location: openInline ? "inline" : "sidebar",
    });
    // Re-push so CM6 field data (and any stale inline composer) tracks the store.
    this.pushEditorThreadsForFile(file.path);
  }

  openFileCommentForActiveNote(ctx?: MarkdownView | MarkdownFileInfo): void {
    const file = (ctx && "file" in ctx ? ctx.file : null) ?? this.app.workspace.getActiveFile();
    if (!file || !file.path.endsWith(".md")) {
      new Notice("Open a markdown note first.");
      return;
    }

    // File-level threads have no anchor position to render an inline card at:
    // the composer lives in the sidebar list, where the thread is created on save.
    this.store.getState().setPendingNewThread({
      filePath: file.path,
      anchor: null,
      quote: null,
      location: "sidebar",
    });
    this.pushEditorThreadsForFile(file.path);
    // Command-palette triggers can run with the panel closed — reveal it so the
    // composer is visible (no-op when already open).
    void this.activateThreadsView();
  }

  async savePendingNewThread(body: string): Promise<void> {
    const pending = this.store.getState().pendingNewThread;
    if (!pending || body.trim().length === 0) {
      return;
    }

    // On failure createThread notifies and returns null; the pending state is
    // kept so the composer stays open for a retry.
    const threadId = await this.createThread(pending.filePath, pending.anchor ?? undefined, body);
    if (threadId === null) {
      return;
    }

    this.store.getState().clearPendingNewThread();
    // Finishing an image-region composer disarms the selection toggle so the
    // next click/drag on the image does not immediately start another region.
    // Failures keep it armed (pending survives for retry); re-dragging while a
    // composer is open replaces the pending region and stays armed.
    if (pending.location === "image") {
      this.setImageSelectionMode(false);
    }
    // Re-push after clearing so CM6 drops the composer widget (createThread's
    // own push ran while the pending state was still set).
    this.pushEditorThreadsForFile(pending.filePath);
    if (pending.location === "inline") {
      this.store.getState().setSelectedThread(threadId);
      this.openInlineThreadInViews(pending.filePath, threadId);
      this.focusThreadReplyBox(threadId);
    } else {
      this.store.getState().setSelectedThread(threadId);
    }
  }

  cancelPendingNewThread(): void {
    const pending = this.store.getState().pendingNewThread;
    if (!pending) {
      return;
    }
    this.store.getState().clearPendingNewThread();
    if (pending.location === "image") {
      this.setImageSelectionMode(false);
    }
    this.pushEditorThreadsForFile(pending.filePath);
  }

  setImageSelectionMode(enabled: boolean): void {
    this.store.getState().setImageSelectionMode(enabled);
  }

  /**
   * Creates the pending image-region thread (image composer Send): the thread
   * is created with its first message, then dispatched to the picked target
   * (default agent resolution when omitted), mirroring the per-thread Send.
   */
  async sendPendingNewThread(body: string, target?: BatchTarget): Promise<void> {
    const pending = this.store.getState().pendingNewThread;
    if (!pending || body.trim().length === 0) {
      return;
    }
    // On failure createThread notifies and returns null; the pending state is
    // kept so the composer stays open for a retry.
    const threadId = await this.createThread(pending.filePath, pending.anchor ?? undefined, body);
    if (threadId === null) {
      return;
    }
    this.store.getState().clearPendingNewThread();
    if (pending.location === "image") {
      this.setImageSelectionMode(false);
    }
    this.store.getState().setSelectedThread(threadId);
    await this.sendThreadBatch(threadId, target);
  }

  /** Opens a vault-root-relative path referenced by a `vault:` link in a message. */
  openVaultPath(rawPath: string): void {
    const path = decodeURIComponent(rawPath.replace(/^vault:/i, ""));
    const file = this.app.vault.getAbstractFileByPath(path);
    if (!(file instanceof TFile)) {
      new Notice(`Vault file not found: ${path}`);
      return;
    }
    void this.app.workspace.getLeaf(false).openFile(file);
  }

  /**
   * Resolves a vault-root-relative path to a resource URL for CSS/img use
   * (image-region card thumbnails). Returns null when the file is missing or
   * the active adapter cannot serve resource URLs (never throws).
   */
  resolveVaultResourcePath(filePath: string): string | null {
    const file = this.app.vault.getAbstractFileByPath(filePath);
    if (!(file instanceof TFile)) {
      return null;
    }
    try {
      return this.app.vault.adapter.getResourcePath(file.path);
    } catch {
      return null;
    }
  }

  async jumpToThread(filePath: string, thread: CommentThread): Promise<void> {
    const file = this.app.vault.getAbstractFileByPath(filePath);
    if (!(file instanceof TFile)) {
      new Notice(`File not found: ${filePath}`);
      return;
    }

    const targetPath = file.path;

    // Same file: scroll in place. Different file: switch to the tab that
    // already shows it (including deferred background tabs), else open a new
    // tab — never replace the current pane or duplicate an already-open tab.
    const existingLeaf = this.findLeafShowingFile(targetPath);
    let targetLeaf: WorkspaceLeaf;
    if (existingLeaf) {
      targetLeaf = existingLeaf;
      await this.app.workspace.setActiveLeaf(existingLeaf, { focus: true });
      if (typeof existingLeaf.loadIfDeferred === "function") {
        await existingLeaf.loadIfDeferred();
      }
    } else {
      targetLeaf = this.app.workspace.getLeaf("tab");
      await targetLeaf.openFile(file);
    }
    this.store.getState().setSelectedThread(thread.id);

    const view =
      targetLeaf.view instanceof MarkdownView && targetLeaf.view.editor
        ? targetLeaf.view
        : this.app.workspace.getActiveViewOfType(MarkdownView);
    if (
      view?.editor &&
      (!view.file || view.file.path === targetPath) &&
      thread.anchor.kind === "markdown_text"
    ) {
      // Anchor lines are 1-based; the editor uses 0-based lines. Anchor UTF-16
      // offsets are document-absolute, so the cursor lands on the anchor's
      // first line; scrollIntoView then guarantees the whole anchored range is
      // visible (setCursor alone does not scroll distant positions into view).
      const from = { line: Math.max(0, thread.anchor.start_line - 1), ch: 0 };
      const to = { line: Math.max(from.line, thread.anchor.end_line - 1), ch: 0 };
      view.editor.setCursor(from);
      view.editor.scrollIntoView({ from, to }, true);
      view.editor.focus();
    }
  }

  async replyToThread(filePath: string, threadId: string, body: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      const summary = await client.addComment(this.requireVaultId(), threadId, {
        author_role: "user",
        body,
        pending_state: "draft",
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
    } catch (err) {
      new Notice(`Reply failed: ${this.errorMessage(err)}`);
    }
  }

  async updateComment(filePath: string, threadId: string, commentId: string, body: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      const summary = await client.updateComment(this.requireVaultId(), threadId, commentId, body);
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      if (msg.includes("failed (409)")) {
        // Draft became sent mid-edit: resync so the re-render shows the new state.
        await this.refreshFileThreads(filePath);
        return;
      }
      new Notice(`Save failed: ${this.errorMessage(err)}`);
    }
  }

  async deleteComment(filePath: string, threadId: string, commentId: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      await client.deleteComment(this.requireVaultId(), threadId, commentId);
    } catch (err) {
      new Notice(`Delete failed: ${this.errorMessage(err)}`);
      return;
    }

    // The daemon deletes the whole thread when its last message was removed —
    // refetch and reconcile instead of assuming the thread survives.
    await this.refreshFileThreads(filePath);
  }

  async sendThreadBatch(threadId: string, targetOverride?: BatchTarget): Promise<void> {
    const target: BatchTarget = targetOverride ?? this.resolveDefaultSendTarget();
    try {
      await this.dispatchBatch([threadId], target, this.currentSettings.autoSubmitBatch);
    } catch (err) {
      new Notice(`Send failed: ${this.errorMessage(err)}`);
    }
  }

  resolveDefaultSendTarget(): BatchTarget {
    return resolveAutoSendTarget(
      this.store.getState().ptySessions,
      this.getDefaultPreset().id,
    );
  }

  setAutosyncOpenThreads(enabled: boolean): void {
    this.store.getState().setAutosyncOpenThreads(enabled);
    void this.applySettingsUpdate({
      ...this.currentSettings,
      autosyncOpenThreads: enabled,
    });
  }

  setSidebarScope(scope: SidebarScope): void {
    this.store.getState().setSidebarScope(scope);
    void this.applySettingsUpdate({ ...this.currentSettings, sidebarScope: scope });
  }

  setStatusFilter(filter: StatusFilter): void {
    this.store.getState().setStatusFilter(filter);
    void this.applySettingsUpdate({ ...this.currentSettings, statusFilter: filter });
  }

  setSearchQuery(query: string): void {
    this.store.getState().setSearchQuery(query);
  }

  setSelectedTags(tags: readonly string[]): void {
    this.setTagFilters(tags, this.store.getState().excludedTags);
  }

  setTagFilters(selectedTags: readonly string[], excludedTags: readonly string[]): void {
    this.store.getState().setTagFilters(selectedTags, excludedTags);
    const next = this.store.getState();
    void this.applySettingsUpdate({
      ...this.currentSettings,
      selectedTags: next.selectedTags,
      excludedTags: next.excludedTags,
    });
  }

  setSortOrder(order: SortOrder): void {
    this.store.getState().setSortOrder(order);
    void this.applySettingsUpdate({ ...this.currentSettings, sortOrder: order });
  }

  setGroupByFile(enabled: boolean): void {
    this.store.getState().setGroupByFile(enabled);
    void this.applySettingsUpdate({ ...this.currentSettings, groupByFile: enabled });
  }

  setTagFilter(tag: string): void {
    this.setTagFilters([tag], []);
  }

  async setThreadTags(threadId: string, tags: readonly string[]): Promise<void> {
    const client = await this.requireClient();
    if (!client) return;
    try {
      await client.setThreadTags(this.requireVaultId(), threadId, tags);
    } catch (err) {
      new Notice(`Failed to update tags: ${this.errorMessage(err)}`);
    }
  }

  /**
   * Pulls a pending_agent thread back to draft. The daemon publishes
   * `thread.updated`, whose WS event refreshes the local store — no manual
   * upsert here.
   */
  async unsendThread(threadId: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      await client.unsendThread(this.requireVaultId(), threadId);
    } catch (err) {
      if (this.isNotPendingConflict(err)) {
        // BUG-15: the daemon already auto-reverted this thread (batch PTY exit
        // or orphan sweep). A refreshed draft means the "unsend" goal is
        // already satisfied — sync silently. Anything else (e.g. the agent
        // already replied) gets a targeted Notice instead of a failure for a
        // stale action.
        const refreshed = await this.syncThreadFromDaemon(client, threadId);
        if (refreshed === null) {
          new Notice(`Unsend failed: could not refresh thread state (${this.errorMessage(err)})`);
        } else if (refreshed.thread.pending_state !== "draft") {
          new Notice("Thread is no longer pending — the agent already replied.");
        }
        return;
      }
      new Notice(`Unsend failed: ${this.errorMessage(err)}`);
    }
  }

  /** True when a daemon error is the 409 not_pending conflict (BUG-15). */
  private isNotPendingConflict(err: unknown): boolean {
    const msg = this.errorMessage(err);
    return msg.includes("(409)") && msg.includes("not_pending");
  }

  /**
   * True when a daemon error is a 404 — the resource was never tracked
   * (MIN-PLG-4: the rename endpoint answers 200 for untracked files, so a 404
   * here is the benign "never tracked" case, not a genuine failure).
   */
  private isDaemonNotFound(err: unknown): boolean {
    const msg = this.errorMessage(err);
    return msg.includes("failed (404)");
  }

  /**
   * Re-fetches one thread from the daemon and upserts it into the store.
   * Returns null when the refresh itself fails (thread deleted, daemon down).
   */
  private async syncThreadFromDaemon(
    client: ParleyDaemonClient,
    threadId: string,
  ): Promise<ThreadSummaryDto | null> {
    const vaultId = this.store.getState().vaultId;
    if (!vaultId) {
      return null;
    }
    try {
      const summary = await client.getThread(vaultId, threadId);
      if (this.unloaded || this.daemonClient !== client) {
        return null;
      }
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
      return summary;
    } catch {
      return null;
    }
  }

  /**
   * Unsends a pending thread and re-dispatches it to the PTY session its
   * original batch targeted, when that session is still alive. Otherwise a
   * fresh agent terminal is spawned from the default preset and the batch is
   * resent there, so a dead target never dead-ends the resend.
   */
  async resendThread(threadId: string): Promise<void> {
    const summary = this.store
      .getState()
      .vaultThreadSummaries.find((s) => s.thread.id === threadId);
    if (!summary || summary.thread.pending_state !== "pending_agent") {
      new Notice("Only pending threads can be resent.");
      return;
    }
    // Capture before unsend: the daemon clears active_batch_id on the way back.
    const batchId = summary.thread.active_batch_id;

    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      await client.unsendThread(this.requireVaultId(), threadId);
    } catch (err) {
      if (!this.isNotPendingConflict(err)) {
        new Notice(`Unsend failed: ${this.errorMessage(err)}`);
        return;
      }
      // BUG-15: 409 not_pending means the daemon already auto-reverted this
      // thread (its batch's PTY session exited, or the orphan sweep). Refresh
      // and re-dispatch only when it is genuinely back in draft; never blindly
      // retry and never double-dispatch an already-answered thread.
      const refreshed = await this.syncThreadFromDaemon(client, threadId);
      if (refreshed === null) {
        new Notice(`Resend failed: could not refresh thread state (${this.errorMessage(err)})`);
        return;
      }
      if (refreshed.thread.pending_state !== "draft") {
        new Notice(
          "Agent already replied — the thread is no longer pending, so there is nothing to resend.",
        );
        return;
      }
      // Back in draft: fall through to the dispatch below (store refreshed above).
    }

    let targetSessionId: string | null = null;
    let batchRecordUnreachable = false;
    if (batchId) {
      try {
        const manifest = await client.getBatch(this.requireVaultId(), batchId);
        targetSessionId = manifest.target_pty_session_id;
      } catch {
        // Manifest pruned or unreadable: fall back to a freshly spawned terminal.
        batchRecordUnreachable = true;
      }
    }

    const session = targetSessionId
      ? this.store.getState().ptySessions.find(
          (s) => s.session_id === targetSessionId && s.is_running,
        )
      : undefined;

    try {
      if (session) {
        // Resend means "get the agent moving": auto-submit the handoff prompt.
        await this.dispatchBatch([threadId], { kind: "existing", sessionId: session.session_id }, true);
        return;
      }

      // The original terminal is gone (or its batch record is unreachable):
      // spawn a fresh agent terminal from the default preset and resend there.
      await this.dispatchBatch([threadId], { kind: "spawn", presetId: this.getDefaultPreset().id }, true);
      new Notice(
        batchRecordUnreachable
          ? "Original terminal is gone and the batch record was unreachable — opened a new agent terminal and resent."
          : "Original terminal is gone — opened a new agent terminal and resent.",
      );
    } catch (err) {
      new Notice(`Resend failed: ${this.errorMessage(err)}`);
    }
  }

  /**
   * Re-fetches the daemon's file document and reconciles the local store:
   * upserts surviving threads, drops any that no longer exist.
   */
  private async refreshFileThreads(filePath: string): Promise<void> {
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      return;
    }

    try {
      const doc = await client.getFileThreadsDocument(vaultId, filePath);
      const surviving = new Set(doc.threads.map((t) => t.id));
      for (const thread of doc.threads) {
        this.store.getState().upsertThread(filePath, thread);
      }
      for (const known of this.store.getState().threadsByFile[filePath] ?? []) {
        if (!surviving.has(known.id)) {
          this.store.getState().removeThreadById(known.id, filePath);
        }
      }
    } catch {
      // File is not tracked yet — nothing to reconcile.
    }

    this.pushEditorThreadsForFile(filePath);
  }

  /**
   * §9.3 decision 3: explicit user action that eagerly loads ALL threads via
   * listThreads(status: "all"). Full replacement through applyVaultThreadSnapshot
   * (slice-6 P2): threads deleted daemon-side while events were missed — the
   * exact recovery scenario — must leave the store, or stale cards 404 on
   * click. The snapshot action dedupes/buckets by thread.id, so a bulk refresh
   * still can never create duplicate summaries. Per-file lazy loading remains
   * the default.
   */
  async refreshAllThreads(): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }
    const vaultId = this.store.getState().vaultId;
    if (!vaultId) {
      return;
    }

    try {
      const summaries = await client.listThreads(vaultId, { status: "all" });
      if (this.unloaded || this.daemonClient !== client) {
        return;
      }
      // Full replacement, not merge-only: a thread absent from the snapshot
      // was deleted daemon-side and must be removed (bucket + summary).
      this.applyVaultThreadSnapshot(summaries);
      const activeFilePath = this.store.getState().activeFilePath;
      if (activeFilePath !== null) {
        this.pushEditorThreadsForFile(activeFilePath);
      }
    } catch (err) {
      new Notice(`Refresh failed: ${this.errorMessage(err)}`);
    }
  }

  async acceptSuggestion(filePath: string, thread: CommentThread): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      const summary = await acceptThreadSuggestion({
        vaultId: this.store.getState().vaultId ?? "",
        filePath,
        thread,
        client,
        findOpenEditor: (p) => this.getOpenEditorHandle(p),
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
      new Notice("Suggestion applied.");
    } catch (err) {
      if (err instanceof SuggestionConflictError) {
        new Notice(`Accept blocked: ${err.message}`);
      } else {
        new Notice(`Accept failed: ${this.errorMessage(err)}`);
      }
    }
  }

  async rejectSuggestion(filePath: string, thread: CommentThread): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      const summary = await rejectThreadSuggestion({
        vaultId: this.store.getState().vaultId ?? "",
        thread,
        client,
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
    } catch (err) {
      new Notice(`Reject failed: ${this.errorMessage(err)}`);
    }
  }

  async setResolved(filePath: string, threadId: string, resolved: boolean): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      const summary = await client.resolveThread(this.requireVaultId(), threadId, {
        resolved,
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
    } catch (err) {
      new Notice(`Update failed: ${this.errorMessage(err)}`);
    }
  }

  async reanchorToSelection(filePath: string, threadId: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    const view = this.app.workspace.getActiveViewOfType(MarkdownView);
    if (!view || view.file?.path !== filePath) {
      new Notice("Open the file and select the new target text.");
      return;
    }
    const anchor = this.buildAnchorFromEditor(view.editor);
    if (!anchor) {
      return;
    }

    try {
      const summary = await client.reanchorThread(this.requireVaultId(), threadId, {
        anchor,
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
    } catch (err) {
      new Notice(`Re-anchor failed: ${this.errorMessage(err)}`);
    }
  }

  async deleteThread(filePath: string, threadId: string): Promise<void> {
    const client = await this.requireClient();
    if (!client) {
      return;
    }

    try {
      await client.deleteThread(this.requireVaultId(), threadId);
      this.store.getState().removeThreadById(threadId, filePath);
      this.pushEditorThreadsForFile(filePath);
    } catch (err) {
      new Notice(`Delete failed: ${this.errorMessage(err)}`);
    }
  }

  async markThreadRead(filePath: string, threadId: string): Promise<void> {
    const state = this.store.getState();
    const summary = state.vaultThreadSummaries.find(
      (s) => s.file_path === filePath && s.thread.id === threadId,
    );
    if (!summary || !summary.thread.unread) {
      return;
    }

    // MIN-PLG-9: the store still says unread until the daemon round-trip
    // lands; dedupe the rapid deselect/reselect race so one thread never
    // fires concurrent setThreadUnread requests.
    if (this.inFlightReads.has(threadId)) {
      return;
    }
    this.inFlightReads.add(threadId);
    try {
      const client = await this.requireClient();
      if (!client) {
        return;
      }

      try {
        const updated = await client.setThreadUnread(this.requireVaultId(), threadId, false);
        this.store.getState().upsertThread(updated.file_path, updated.thread);
        this.pushEditorThreadsForFile(updated.file_path);
      } catch {
        // Non-fatal: the unread flag will clear on the next refresh.
      }
    } finally {
      this.inFlightReads.delete(threadId);
    }
  }

  // Serializes every agent dispatch (batch bar + per-thread Send) so concurrent
  // sends cannot interleave PTY prompt injection or double-spawn a session.
  private dispatchQueue: Promise<unknown> = Promise.resolve();

  private enqueueAgentDispatch<T>(work: () => Promise<T>): Promise<T> {
    const run = this.dispatchQueue.then(work);
    this.dispatchQueue = run.then(
      () => undefined,
      () => undefined,
    );
    return run;
  }

  async dispatchBatch(
    threadIds: readonly string[],
    target: BatchTarget,
    autoSubmit: boolean,
  ): Promise<void> {
    // Mark before enqueueing so Send buttons stay disabled while the batch is
    // queued AND running — a second click inside that window would otherwise
    // enqueue a zero-draft batch and inject a duplicate handoff prompt.
    for (const id of threadIds) {
      this.store.getState().markThreadDispatching(id);
    }
    try {
      await this.enqueueAgentDispatch(() => this.runDispatchBatch(threadIds, target, autoSubmit));
    } finally {
      for (const id of threadIds) {
        this.store.getState().clearThreadDispatching(id);
      }
    }
  }

  private async runDispatchBatch(
    threadIds: readonly string[],
    target: BatchTarget,
    autoSubmit: boolean,
  ): Promise<void> {
    await this.ensureConnectedAndSynced();
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      throw new Error("Parley daemon is not connected.");
    }

    if (target.kind === "headless") {
      await client.createBatch(vaultId, threadIds, undefined, false);
      this.store.getState().clearExcludeOnDispatch(threadIds);
      new Notice(
        `Review batch of ${threadIds.length} thread${threadIds.length === 1 ? "" : "s"} dispatched for external watcher / MCP.`,
      );
      return;
    }

    let sessionId: string | null = null;
    if (target.kind === "spawn") {
      const preset =
        this.getPresets().find((p) => p.id === target.presetId) ?? this.getDefaultPreset();
      await this.activateTerminalView();
      const created = await this.spawnSession(preset);
      sessionId = created.session_id;

      // Wait for the fresh PTY to report running (bounded 1.5 s settle).
      const deadline = Date.now() + 1500;
      while (Date.now() < deadline) {
        const session = this.store
          .getState()
          .ptySessions.find((s) => s.session_id === sessionId);
        if (!session || session.is_running) {
          break;
        }
        await sleep(100);
      }
    } else {
      sessionId = target.sessionId;
      await this.activateTerminalView();
    }

    await client.createBatch(vaultId, threadIds, sessionId ?? undefined, autoSubmit);
    this.store.getState().clearExcludeOnDispatch(threadIds);
    new Notice(`Review batch of ${threadIds.length} thread${threadIds.length === 1 ? "" : "s"} sent.`);
  }

  // ------------------------------------------------------------------
  // CM6 / workspace helpers
  // ------------------------------------------------------------------

  private getOpenCm6View(filePath: string): EditorView | null {
    return this.cm6Views.get(filePath)?.[0] ?? null;
  }

  private getOpenEditorHandle(filePath: string): OpenEditorHandle | null {
    const cm6View = this.getOpenCm6View(filePath);
    if (!cm6View) {
      return null;
    }
    return {
      getDocText: () => cm6View.state.doc.toString(),
      replaceRange: (from, to, insertText) => {
        cm6View.dispatch({ changes: { from, to, insert: insertText } });
      },
    };
  }

  private pushEditorThreadsForFile(filePath: string): void {
    const state = this.store.getState();
    const fileThreads = state.threadsByFile[filePath];
    const threads: readonly CommentThread[] =
      fileThreads ??
      state.vaultThreadSummaries
        .filter((s) => s.file_path === filePath)
        .map((s) => s.thread);

    const views = this.cm6Views.get(filePath);
    if (!views || views.length === 0) {
      return;
    }
    for (const cm6View of views) {
      cm6View.dispatch({
        effects: setParleyEditorThreads.of({
          filePath,
          threads,
          selectedThreadId: state.selectedThreadId,
          pendingNewThread: state.pendingNewThread,
        }),
      });
    }
  }

  closeInlineThread(filePath: string): void {
    const views = this.cm6Views.get(filePath);
    if (!views) {
      return;
    }
    for (const cm6View of views) {
      cm6View.dispatch({ effects: setParleyInlineThread.of(null) });
    }
  }

  private openInlineThreadInViews(filePath: string, threadId: string): void {
    const views = this.cm6Views.get(filePath);
    if (!views) {
      return;
    }
    for (const cm6View of views) {
      cm6View.dispatch({ effects: setParleyInlineThread.of(threadId) });
    }
  }

  /** Best-effort focus of a thread card's reply box. The inline block widget
      mounts asynchronously after the dispatch, so retry briefly. Never an error path.
      Scoped to the inline card: the sidebar list card carries data-thread-id too,
      and with a left-docked panel DOM order would focus the wrong textarea. */
  private focusThreadReplyBox(threadId: string, attempt = 0): void {
    try {
      const el = document.querySelector<HTMLTextAreaElement>(
        `[data-parley-inline-card="${CSS.escape(threadId)}"] .parley-textarea`,
      );
      if (el) {
        el.focus();
        return;
      }
    } catch {
      return;
    }
    if (attempt < 6) {
      window.setTimeout(() => this.focusThreadReplyBox(threadId, attempt + 1), 150);
    }
  }

  private buildAnchorFromEditor(editor: Editor): MarkdownTextAnchor | null {
    const from = editor.posToOffset(editor.getCursor("from"));
    const to = editor.posToOffset(editor.getCursor("to"));
    try {
      return buildMarkdownAnchorFromDoc(editor.getValue(), from, to);
    } catch (err) {
      new Notice(`Cannot anchor selection: ${this.errorMessage(err)}`);
      return null;
    }
  }

  private async createThread(
    filePath: string,
    anchor?: ThreadAnchor,
    body?: string,
  ): Promise<string | null> {
    const client = await this.requireClient();
    if (!client) {
      return null;
    }

    try {
      // With a body the daemon creates the thread with its first message
      // (composer save); without one it creates an empty thread.
      const summary = await client.createThreadSummary(this.requireVaultId(), {
        file_path: filePath,
        anchor,
        body,
      });
      this.store.getState().upsertThread(summary.file_path, summary.thread);
      this.pushEditorThreadsForFile(summary.file_path);
      new Notice("Thread created.");
      return summary.thread.id;
    } catch (err) {
      new Notice(`Create thread failed: ${this.errorMessage(err)}`);
      return null;
    }
  }

  private syncFileNoteButtons(): void {
    if (
      typeof document === "undefined" ||
      typeof this.app?.workspace?.getLeavesOfType !== "function"
    ) {
      return;
    }
    for (const leaf of this.app.workspace.getLeavesOfType("markdown")) {
      const view = leaf.view;
      if (!(view instanceof MarkdownView)) {
        continue;
      }
      const actionsEl = view.containerEl?.querySelector<HTMLElement>(
        ".view-header .view-actions",
      );
      if (!actionsEl || actionsEl.querySelector("[data-parley-add-file-note]")) {
        continue;
      }
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "parley-add-file-note-btn";
      btn.setAttribute("data-parley-add-file-note", "true");
      btn.title = "Add a file-level Parley note";
      btn.textContent = "+ Add File Note";
      btn.addEventListener("click", (event) => {
        event.stopPropagation();
        this.openFileCommentForActiveNote(view);
      });
      actionsEl.prepend(btn);
    }
  }

  /**
   * Injects the image-region select toggle into every raw-image leaf's view
   * header (mirrors syncFileNoteButtons): prepended into
   * `.view-header .view-actions`, marked with `data-parley-image-select`,
   * re-synced (never duplicated) on the same leaf events. The click toggles
   * the transient imageSelectionMode; Ctrl/Cmd+drag on the image works with
   * or without the toggle armed.
   */
  private syncImageSelectButtons(): void {
    if (
      typeof document === "undefined" ||
      typeof this.app?.workspace?.iterateAllLeaves !== "function"
    ) {
      return;
    }
    const armed = this.store.getState().imageSelectionMode;
    this.app.workspace.iterateAllLeaves((leaf) => {
      const view = leaf.view as unknown as {
        file?: { path?: string };
        containerEl?: HTMLElement;
      };
      const filePath = view.file?.path;
      if (filePath === undefined || !isImageFilePath(filePath)) {
        return;
      }
      const actionsEl = view.containerEl?.querySelector<HTMLElement>(
        ".view-header .view-actions",
      );
      if (!actionsEl) {
        return;
      }
      let btn = actionsEl.querySelector<HTMLButtonElement>("[data-parley-image-select]");
      if (btn === null) {
        btn = document.createElement("button");
        btn.type = "button";
        btn.className = "parley-image-select-btn";
        btn.setAttribute("data-parley-image-select", "true");
        btn.innerHTML = IMAGE_REGION_SELECT_ICON_SVG;
        btn.addEventListener("click", (event) => {
          event.stopPropagation();
          this.setImageSelectionMode(!this.store.getState().imageSelectionMode);
        });
        actionsEl.prepend(btn);
      }
      btn.classList.toggle("is-active", armed);
      btn.setAttribute("aria-pressed", String(armed));
      btn.setAttribute("aria-label", "Toggle image region selection");
      btn.title = armed
        ? "Image region selection is on — drag on the image to anchor a thread (Ctrl+drag works any time)"
        : "Select an image region to start a thread — or Ctrl+drag any time";
    });
  }

  /**
   * Finds any workspace leaf already showing a file, regardless of view type
   * or whether Obsidian has deferred the background tab (DeferredView has no
   * `view.file`; its path lives in `leaf.getViewState().state.file`).
   */
  private findLeafShowingFile(filePath: string): WorkspaceLeaf | null {
    const utilityViewTypes = new Set([
      "backlink",
      "outgoing-link",
      "outline",
      "localgraph",
      "file-explorer",
      "search",
      "tag",
      "bookmarks",
    ]);
    const activeLeaf = this.app.workspace.activeLeaf;
    const loadedMarkdown: WorkspaceLeaf[] = [];
    const loadedOther: WorkspaceLeaf[] = [];
    const deferredMarkdown: WorkspaceLeaf[] = [];
    const deferredOther: WorkspaceLeaf[] = [];

    this.app.workspace.iterateAllLeaves((leaf) => {
      const view = leaf.view as unknown as { file?: { path?: string } } | undefined;
      if (view?.file?.path === filePath) {
        if (leaf.view instanceof MarkdownView) {
          loadedMarkdown.push(leaf);
        } else {
          loadedOther.push(leaf);
        }
        return;
      }
      if (typeof leaf.getViewState !== "function") {
        return;
      }
      const viewState = leaf.getViewState();
      const stateFile = (viewState?.state as { file?: unknown } | undefined)?.file;
      if (stateFile !== filePath) {
        return;
      }
      if (viewState.type === "markdown") {
        deferredMarkdown.push(leaf);
      } else if (!utilityViewTypes.has(viewState.type)) {
        deferredOther.push(leaf);
      }
    });

    const pick = (list: readonly WorkspaceLeaf[]): WorkspaceLeaf | null => {
      if (list.length === 0) return null;
      return (activeLeaf && list.includes(activeLeaf) ? activeLeaf : list[0]) ?? null;
    };

    return (
      pick(loadedMarkdown) ??
      pick(loadedOther) ??
      pick(deferredMarkdown) ??
      pick(deferredOther)
    );
  }

  /**
   * Mounts/unmounts the image-region overlay for the active raw image leaf.
   * Driven by file-open/active-leaf-change (via onActiveFileChanged) and
   * layout-change; the overlay re-resolves itself when its <img> detaches.
   */
  private syncImageOverlay(): void {
    if (typeof document === "undefined") {
      return;
    }
    this.cancelImageOverlayRetry();
    const file = this.app.workspace.getActiveFile();
    const filePath = file?.path ?? null;
    if (filePath === null || !isImageFilePath(filePath)) {
      this.unmountImageOverlay();
      return;
    }
    const imgEl = this.findImageElForFile(filePath);
    if (imgEl === null) {
      this.unmountImageOverlay();
      // The <img> may not be in the DOM yet (async image render): retry a few
      // times on short timeouts instead of never mounting the overlay.
      if (shouldRetryImageOverlaySync(this.imageOverlayRetriesUsed)) {
        this.imageOverlayRetriesUsed += 1;
        this.imageOverlayRetryTimer = window.setTimeout(() => {
          this.imageOverlayRetryTimer = null;
          this.syncImageOverlay();
        }, IMAGE_OVERLAY_RETRY_DELAY_MS);
      }
      return;
    }
    this.imageOverlayRetriesUsed = 0;
    this.mountImageOverlay(filePath, imgEl);
  }

  /** Cancels a pending overlay-sync retry timer, if any. */
  private cancelImageOverlayRetry(): void {
    const timer = this.imageOverlayRetryTimer;
    this.imageOverlayRetryTimer = null;
    if (timer !== null) {
      window.clearTimeout(timer);
    }
  }

  private findImageElForFile(filePath: string): HTMLImageElement | null {
    const leaf = this.findLeafShowingFile(filePath);
    const imgEl = leaf?.view.containerEl?.querySelector<HTMLImageElement>("img") ?? null;
    if (imgEl !== null) {
      return imgEl;
    }
    // Image-viewer leaves may not expose `file`; fall back to the focused
    // leaf when it is showing the active image file.
    const activeLeaf = this.app.workspace.activeLeaf;
    return activeLeaf?.view.containerEl?.querySelector<HTMLImageElement>("img") ?? null;
  }

  private mountImageOverlay(filePath: string, imgEl: HTMLImageElement): void {
    if (this.imageOverlayRoot === null) {
      this.imageOverlayEl = document.createElement("div");
      this.imageOverlayEl.className = "parley-image-overlay-mount";
      document.body.appendChild(this.imageOverlayEl);
      this.imageOverlayRoot = createRoot(this.imageOverlayEl);
    }
    this.imageOverlayRoot.render(
      <ImageRegionOverlay
        controller={this}
        filePath={filePath}
        imgEl={imgEl}
        onDetached={() => this.syncImageOverlay()}
      />,
    );
  }

  private unmountImageOverlay(): void {
    this.cancelImageOverlayRetry();
    const root = this.imageOverlayRoot;
    const el = this.imageOverlayEl;
    this.imageOverlayRoot = null;
    this.imageOverlayEl = null;
    if (root !== null) {
      root.unmount();
      el?.remove();
    }
  }

  private async onActiveFileChanged(): Promise<void> {
    this.syncFileNoteButtons();
    this.syncImageSelectButtons();
    this.syncImageOverlay();
    const file = this.app.workspace.getActiveFile();
    const filePath = file?.path ?? null;
    if (filePath !== null && filePath.endsWith(".md")) {
      this.lastMarkdownFilePath = filePath;
    }
    if (this.store.getState().activeFilePath !== filePath) {
      this.store.getState().setActiveFilePath(filePath);
    }

    // Image files participate too: the overlay reads thread summaries from the
    // store, and per-file navigation must load them even when the vault-wide
    // boot snapshot was skipped (scope != vault at startup).
    if (filePath === null || (!filePath.endsWith(".md") && !isImageFilePath(filePath))) {
      return;
    }

    // NIT-PLG-3: Obsidian fires both a vault file event and `active-leaf-change`
    // for one navigation. Coalesce per-path fetches so a single navigation
    // issues one getFileThreadsDocument request.
    const inflight = this.activeFileFetch;
    if (inflight !== null && inflight.path === filePath) {
      await inflight.promise;
      return;
    }

    const task = this.fetchFileThreadsForNavigation(filePath);
    this.activeFileFetch = { path: filePath, promise: task };
    try {
      await task;
    } finally {
      if (this.activeFileFetch?.promise === task) {
        this.activeFileFetch = null;
      }
    }
  }

  private async fetchFileThreadsForNavigation(filePath: string): Promise<void> {
    try {
      await this.ensureConnectedAndSynced();
    } catch {
      return;
    }

    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      return;
    }

    try {
      const doc = await client.getFileThreadsDocument(vaultId, filePath);
      for (const thread of doc.threads) {
        this.store.getState().upsertThread(filePath, thread);
      }
    } catch {
      // File is not tracked yet — nothing to load.
    }

    if (this.store.getState().activeFilePath === filePath) {
      this.pushEditorThreadsForFile(filePath);
    }
  }

  private async onFileRenamed(newPath: string, oldPath: string): Promise<void> {
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      // No daemon to confirm the rename against: never move local state ahead
      // of the daemon (MIN-PLG-4). The next file.renamed event, file open, or
      // refresh re-syncs.
      return;
    }

    try {
      await client.renameVaultPath(vaultId, oldPath, newPath);
    } catch (err) {
      // MIN-PLG-4 (slice-6 P2): the rename endpoint answers 200 for untracked
      // files, so a 404 here is the benign "never tracked" case. Any other
      // failure is genuine — the daemon's watcher does not observe renames, so
      // without a signal the thread would be orphaned under the old path with
      // no user-visible indication and no repair channel. Keep local state
      // under the old path (move only on success), surface the failure, and
      // re-sync the vault snapshot so the orphan heals once the daemon is
      // reachable and its authoritative view can be applied.
      if (!this.isDaemonNotFound(err)) {
        new Notice(`Rename sync failed: ${this.errorMessage(err)}`);
        void this.resyncVaultThreadsAfterGap(client, this.connectionGeneration);
      }
      return;
    }

    const state = this.store.getState();
    const movedThreads = state.threadsByFile[oldPath] ?? [];
    for (const thread of movedThreads) {
      state.upsertThread(newPath, thread);
      state.removeThreadById(thread.id, oldPath);
    }
    if (state.activeFilePath === oldPath) {
      state.setActiveFilePath(newPath);
    }

    this.pushEditorThreadsForFile(newPath);
  }

  private async reconcileBufferFromEditor(filePath: string, docText: string): Promise<void> {
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (!client || !vaultId) {
      return;
    }

    try {
      const doc = await client.reconcileBuffer(vaultId, {
        file_path: filePath,
        document_text: docText,
      });
      for (const thread of doc.threads) {
        this.store.getState().upsertThread(filePath, thread);
      }
      if (this.store.getState().activeFilePath === filePath) {
        this.pushEditorThreadsForFile(filePath);
      }
    } catch {
      // Non-fatal: the next event or file open re-syncs.
    }
  }

  private async handleDomainEvent(
    client: ParleyDaemonClient,
    vaultId: string,
    generation: number,
    envelope: DomainEventEnvelopeDto,
  ): Promise<void> {
    const isCurrent = () =>
      !this.unloaded && generation === this.connectionGeneration && this.daemonClient === client;

    switch (envelope.event) {
      case "thread.created":
      case "thread.updated":
      case "suggestion.added":
      case "suggestion.decided":
      case "anchors.reconciled": {
        if (envelope.event === "anchors.reconciled" && !envelope.thread_id) {
          // File-level reconcile from the vault watcher: refresh every thread of the file.
          if (!envelope.file_path) {
            return;
          }
          try {
            const doc = await client.getFileThreadsDocument(vaultId, envelope.file_path);
            if (!isCurrent()) {
              return;
            }
            for (const thread of doc.threads) {
              this.store.getState().upsertThread(envelope.file_path, thread);
            }
            this.pushEditorThreadsForFile(envelope.file_path);
          } catch {
            // File may have been deleted concurrently.
          }
          return;
        }
        if (!envelope.thread_id) {
          return;
        }
        try {
          const summary = await client.getThread(vaultId, envelope.thread_id);
          if (!isCurrent()) {
            return;
          }
          this.store.getState().upsertThread(summary.file_path, summary.thread);
          this.pushEditorThreadsForFile(summary.file_path);
        } catch {
          // Thread may have been deleted concurrently.
        }
        return;
      }

      case "thread.question_asked": {
        if (!envelope.thread_id) {
          return;
        }
        try {
          const summary = await client.getThread(vaultId, envelope.thread_id);
          if (!isCurrent()) {
            return;
          }
          this.store.getState().upsertThread(summary.file_path, summary.thread);
          this.pushEditorThreadsForFile(summary.file_path);

          const payload = envelope.payload;
          const authorName =
            typeof payload === "object" &&
            payload !== null &&
            "author_name" in payload &&
            typeof payload.author_name === "string" &&
            payload.author_name.length > 0
              ? payload.author_name
              : "agent";
          const preview =
            typeof payload === "object" &&
            payload !== null &&
            "preview" in payload &&
            typeof payload.preview === "string"
              ? payload.preview
              : "";

          const notice = new Notice(
            `${authorName} asked on ${summary.file_path}${preview ? ": " + preview : ""} (click to open)`,
            12000,
          );
          if (notice.noticeEl) {
            notice.noticeEl.style.cursor = "pointer";
            notice.noticeEl.addEventListener("click", () => {
              void this.jumpToThread(summary.file_path, summary.thread);
              notice.hide?.();
            });
          }
        } catch {
          // Thread may have been deleted concurrently.
        }
        return;
      }

      case "thread.deleted": {
        if (!envelope.thread_id) {
          return;
        }
        // Slice-6 P3: omit the event's path so removeThreadById scans EVERY
        // bucket — the daemon publishes deletes with its canonical path, which
        // can differ from where the thread is cached (client-relative divergence);
        // a path-scoped scan would miss it and orphan the summary (stale card).
        // The all-bucket scan also drops the summary and clears the selection.
        this.store.getState().removeThreadById(envelope.thread_id);
        if (envelope.file_path) {
          this.pushEditorThreadsForFile(envelope.file_path);
        }
        return;
      }

      case "file.renamed": {
        try {
          const summaries = await client.listThreads(vaultId, { status: "all" });
          if (!isCurrent()) {
            return;
          }
          this.applyVaultThreadSnapshot(summaries);
        } catch {
          // A reconnect will resync.
        }
        const activeFilePath = this.store.getState().activeFilePath;
        if (activeFilePath) {
          this.pushEditorThreadsForFile(activeFilePath);
        }
        return;
      }

      default:
        return;
    }
  }

  private async requireClient(): Promise<ParleyDaemonClient | null> {
    try {
      await this.ensureConnectedAndSynced();
    } catch {
      new Notice("Parley daemon is not connected.");
      return null;
    }
    const client = this.daemonClient;
    if (!client || !this.store.getState().vaultId) {
      new Notice("Parley daemon is not connected.");
      return null;
    }
    return client;
  }

  private requireVaultId(): string {
    return this.store.getState().vaultId ?? "";
  }

  private errorMessage(err: unknown): string {
    return err instanceof Error ? err.message : String(err);
  }

  private refreshAgentDetection(
    presets: readonly AgentPreset[] = this.currentSettings.agentPresets,
  ): Record<string, AgentDetectionResult> {
    this.agentDetection = detectAgentPresets(presets);
    return this.agentDetection;
  }

  private static readonly SETTINGS_FILE_NAME = "settings.json";

  /**
   * Plugin data lives in `<plugin dir>/settings.json` (renamed from Obsidian's
   * default data.json to reflect that it holds plugin settings). No migration:
   * the plugin is not public yet.
   */
  private settingsFilePath(): string {
    return `${this.manifest.dir}/${ParleyPlugin.SETTINGS_FILE_NAME}`;
  }

  override async loadData(): Promise<unknown> {
    const adapter = this.app.vault.adapter;
    const path = this.settingsFilePath();
    if (!(await adapter.exists(path))) {
      return null;
    }
    return JSON.parse(await adapter.read(path));
  }

  override async saveData(data: unknown): Promise<void> {
    await this.app.vault.adapter.write(this.settingsFilePath(), JSON.stringify(data));
  }

  private async loadPluginSettings(): Promise<void> {
    const raw: unknown = await this.loadData();
    const preliminary = mergeParleySettings(raw);
    const detection = this.refreshAgentDetection(preliminary.agentPresets);
    this.currentSettings = mergeParleySettings(raw, detection);
    this.applySidePanelFontSize();
    this.store.getState().setAutosyncOpenThreads(this.currentSettings.autosyncOpenThreads);
    this.store.getState().setSidebarScope(this.currentSettings.sidebarScope);
    this.store.getState().setStatusFilter(this.currentSettings.statusFilter);
    this.store.getState().setSortOrder(this.currentSettings.sortOrder);
    this.store.getState().setGroupByFile(this.currentSettings.groupByFile);
    this.store.getState().setTagFilters(
      this.currentSettings.selectedTags,
      this.currentSettings.excludedTags,
    );
  }

  /**
   * Publishes the sidebar thread text size as a CSS variable consumed by
   * styles.css (.parley-sidebar-root .parley-thread-card). The sidebar-scoped
   * selector keeps the inline editor cards on their own sizing.
   */
  private applySidePanelFontSize(): void {
    if (typeof document === "undefined") {
      return;
    }
    document.body.style.setProperty(
      "--parley-thread-font-size",
      `${this.currentSettings.sidePanelFontSize}px`,
    );
  }

  /**
   * Applies a settings-tab update live: persists it, re-derives dependent state,
   * and re-dials the event socket when the daemon lifecycle changed so the
   * running daemon adopts the new mode without a restart (the spawn-time
   * `--lifecycle` flag only seeds a freshly spawned daemon).
   */
  private async applySettingsUpdate(next: ParleyPluginSettings): Promise<void> {
    const previousLifecycle = this.currentSettings.daemonLifecycle;
    this.currentSettings = next;
    this.applySidePanelFontSize();
    this.refreshAgentDetection(next.agentPresets);
    await this.saveData(next);
    if (next.daemonLifecycle !== previousLifecycle) {
      this.applyDaemonLifecycleChange();
    }
    this.notifyControllerListeners();
  }

  /** Re-dials the event socket so the daemon receives the new `lifecycle` query param. */
  private applyDaemonLifecycleChange(): void {
    const client = this.daemonClient;
    const vaultId = this.store.getState().vaultId;
    if (this.unloaded || !client || !vaultId) {
      return;
    }
    this.startEventStream(client, vaultId, this.connectionGeneration);
  }

  private getVaultBasePath(): string | null {
    const adapter = this.app.vault.adapter;
    if (adapter instanceof FileSystemAdapter) {
      return adapter.getBasePath();
    }
    return null;
  }

  private notifyControllerListeners(): void {
    for (const listener of this.controllerListeners) {
      listener();
    }
  }

  private async activateThreadsView(): Promise<void> {
    const { workspace } = this.app;
    let leaf = workspace.getLeavesOfType(PARLEY_THREADS_VIEW_TYPE)[0] ?? null;
    if (!leaf) {
      leaf = workspace.getRightLeaf(false);
      if (leaf) {
        await leaf.setViewState({ type: PARLEY_THREADS_VIEW_TYPE, active: true });
      }
    }
    if (leaf) {
      await workspace.revealLeaf(leaf);
    }
  }

  private async activateTerminalView(): Promise<void> {
    const { workspace } = this.app;
    let leaf = workspace.getLeavesOfType(PARLEY_TERMINAL_VIEW_TYPE)[0] ?? null;
    if (!leaf) {
      leaf = workspace.getRightLeaf(false);
      if (leaf) {
        await leaf.setViewState({ type: PARLEY_TERMINAL_VIEW_TYPE, active: true });
      }
    }
    if (leaf) {
      await workspace.revealLeaf(leaf);
    }
  }
}
