import { useMemo, useState } from "react";
import { useStore } from "zustand";
import type { CommentThread } from "../protocol";
import type { AgentPreset } from "../settings";
import {
  filterSummaries,
  sortByDocumentOrder,
  stageDrafts,
  type ParleyStore,
  type SidebarScope,
  type StatusFilter,
} from "../state/store";
import { ReviewBatchBar } from "./ReviewBatchBar";
import { ThreadCard } from "./ThreadCard";
import { NewThreadComposer } from "./NewThreadComposer";
import { FileSyncIcon, ImageRegionSelectIcon, RefreshIcon } from "./icons";
import { isImageFilePath } from "../anchors/imageRegion";

export type BatchTarget =
  | { kind: "existing"; sessionId: string }
  | { kind: "spawn"; presetId: string }
  | { kind: "headless" };

/**
 * Host capabilities the sidebar needs. Implemented by the plugin in
 * `main.tsx` (S8); mirrors the `ParleyTerminalController` pattern so UI
 * components stay free of Obsidian/daemon imports.
 */
export interface ParleyThreadsController {
  readonly store: ParleyStore;
  getPresets(): readonly AgentPreset[];
  getDefaultPreset(): AgentPreset;
  getDefaultAutoSubmit(): boolean;
  openCommentForActiveSelection(): void;
  openFileCommentForActiveNote(): void;
  /** Opens a vault-root-relative path from a `vault:` link in a rendered message. */
  openVaultPath(rawPath: string): void;
  /**
   * Resolves a vault-root-relative path to a CSS/img-usable resource URL
   * (desktop `app://` URL), or null when the file is missing or the adapter
   * cannot serve one. Used for image-region card thumbnails.
   */
  resolveVaultResourcePath(filePath: string): string | null;
  /** Creates the pending thread with its first message; no-op when nothing is pending. */
  savePendingNewThread(body: string): Promise<void>;
  cancelPendingNewThread(): void;
  jumpToThread(filePath: string, thread: CommentThread): Promise<void>;
  replyToThread(filePath: string, threadId: string, body: string): Promise<void>;
  updateComment(filePath: string, threadId: string, commentId: string, body: string): Promise<void>;
  deleteComment(filePath: string, threadId: string, commentId: string): Promise<void>;
  sendThreadBatch(threadId: string, targetOverride?: BatchTarget): Promise<void>;
  /** Resolves the "Default agent" pick shared by all target selects. */
  resolveDefaultSendTarget(): BatchTarget;
  /** Creates the pending thread and dispatches it to the target (default agent when omitted). */
  sendPendingNewThread(body: string, target?: BatchTarget): Promise<void>;
  /** Toggles transient image-region selection mode (sidebar header button; not a persisted setting). */
  setImageSelectionMode(enabled: boolean): void;
  /** Persists the sidebar auto-sync toggle (settings + live store mirror). */
  setAutosyncOpenThreads(enabled: boolean): void;
  /** Persists the sidebar scope pill selection (settings + live store mirror). */
  setSidebarScope(scope: SidebarScope): void;
  /** Persists the sidebar status filter selection (settings + live store mirror). */
  setStatusFilter(filter: StatusFilter): void;
  /** Reverts a pending_agent thread back to draft via the daemon unsend endpoint. */
  unsendThread(threadId: string): Promise<void>;
  /** Unsends a pending thread and re-dispatches it to the batch's original terminal. */
  resendThread(threadId: string): Promise<void>;
  acceptSuggestion(filePath: string, thread: CommentThread): Promise<void>;
  rejectSuggestion(filePath: string, thread: CommentThread): Promise<void>;
  setResolved(filePath: string, threadId: string, resolved: boolean): Promise<void>;
  reanchorToSelection(filePath: string, threadId: string): Promise<void>;
  deleteThread(filePath: string, threadId: string): Promise<void>;
  markThreadRead(filePath: string, threadId: string): Promise<void>;
  /** Closes the inline thread card in every editor view showing this file. */
  closeInlineThread(filePath: string): void;
  /**
   * §9.3 decision 3: eagerly load ALL threads (listThreads status=all) and merge
   * them into the store. Explicit user action; per-file lazy loading remains
   * the default. Never rejects.
   */
  refreshAllThreads(): Promise<void>;
  dispatchBatch(
    threadIds: readonly string[],
    target: BatchTarget,
    autoSubmit: boolean,
  ): Promise<void>;
}

export interface ThreadsSidebarProps {
  readonly controller: ParleyThreadsController;
}

const SCOPE_OPTIONS: ReadonlyArray<{ value: SidebarScope; label: string }> = [
  { value: "vault", label: "Vault" },
  { value: "active_file", label: "Active File" },
];

const STATUS_FILTERS: ReadonlyArray<{ value: StatusFilter; label: string }> = [
  { value: "open", label: "Open" },
  { value: "drafts", label: "Drafts" },
  { value: "pending_agent", label: "Pending" },
  { value: "unread", label: "Unread" },
  { value: "all", label: "All" },
];

export function ThreadsSidebar({ controller }: ThreadsSidebarProps) {
  // Subscribe only to stable slices; zustand v5 re-renders on every store
  // change when a selector returns a fresh reference (React error #185).
  const summaries = useStore(controller.store, (s) => s.vaultThreadSummaries);
  const excludedDraftIds = useStore(controller.store, (s) => s.excludedDraftIds);
  const sidebarScope = useStore(controller.store, (s) => s.sidebarScope);
  const statusFilter = useStore(controller.store, (s) => s.statusFilter);
  const activeFilePath = useStore(controller.store, (s) => s.activeFilePath);
  const selectedThreadId = useStore(controller.store, (s) => s.selectedThreadId);
  const pendingNewThread = useStore(controller.store, (s) => s.pendingNewThread);
  const [refreshing, setRefreshing] = useState(false);
  const autosyncOpenThreads = useStore(
    controller.store,
    (s) => s.autosyncOpenThreads,
  );
  const imageSelectionMode = useStore(controller.store, (s) => s.imageSelectionMode);
  const imageSelectionAvailable =
    activeFilePath !== null && isImageFilePath(activeFilePath);
  const [resolvedExpanded, setResolvedExpanded] = useState(false);

  const runRefresh = () => {
    setRefreshing(true);
    void controller.refreshAllThreads().finally(() => setRefreshing(false));
  };

  const filtered = useMemo(
    () => filterSummaries({ summaries, sidebarScope, activeFilePath, statusFilter }),
    [summaries, sidebarScope, activeFilePath, statusFilter],
  );
  const sorted = useMemo(() => sortByDocumentOrder(filtered), [filtered]);

  // The All tab always shows resolved threads as a separate section below
  // the active ones, behind a collapsible labeled divider (collapsed by default).
  const unresolved = useMemo(
    () => sorted.filter((s) => s.thread.status !== "resolved"),
    [sorted],
  );
  const resolved = useMemo(
    () => sorted.filter((s) => s.thread.status === "resolved"),
    [sorted],
  );
  const showResolvedSection = statusFilter === "all" && resolved.length > 0;
  const staged = useMemo(
    () => stageDrafts({ summaries, excludedDraftIds }),
    [summaries, excludedDraftIds],
  );

  return (
    <div className="parley-threads-sidebar">
      <div className="parley-sidebar-header">
        <span className="parley-sidebar-title">Parley Threads</span>
        {staged.items.length > 0 && (
          <span className="parley-sidebar-draft-summary">
            {staged.items.length} draft{staged.items.length === 1 ? "" : "s"} across{" "}
            {staged.fileCount} file{staged.fileCount === 1 ? "" : "s"}
          </span>
        )}
        <button
          type="button"
          className={`parley-sidebar-image-select${imageSelectionMode ? " is-active" : ""}`}
          disabled={!imageSelectionAvailable}
          title={
            !imageSelectionAvailable
              ? "Open an image file to select regions"
              : imageSelectionMode
                ? "Image region selection is on — drag on the image to anchor a thread (Ctrl+drag works any time)"
                : "Select an image region to start a thread"
          }
          aria-label="Toggle image region selection"
          aria-pressed={imageSelectionMode}
          onClick={() => controller.setImageSelectionMode(!imageSelectionMode)}
        >
          <ImageRegionSelectIcon />
        </button>
        <button
          type="button"
          className={`parley-sidebar-autosync${autosyncOpenThreads ? " is-active" : ""}`}
          title={
            autosyncOpenThreads
              ? "Auto-sync on: selecting a thread opens its file and scrolls to it"
              : "Auto-sync off: selecting a thread only expands it here"
          }
          aria-label="Toggle auto-sync of selected thread"
          aria-pressed={autosyncOpenThreads}
          onClick={() =>
            void controller.setAutosyncOpenThreads(!autosyncOpenThreads)
          }
        >
          <FileSyncIcon />
        </button>
        <button
          type="button"
          className={`parley-sidebar-refresh${refreshing ? " is-refreshing" : ""}`}
          disabled={refreshing}
          title="Load all threads across the vault"
          aria-label="Refresh threads"
          onClick={runRefresh}
        >
          <RefreshIcon />
        </button>
      </div>

      <div className="parley-sidebar-toolbar">
        <div className="parley-filter-row">
          <div className="parley-filter-pills">
            {STATUS_FILTERS.map((filter) => (
              <button
                key={filter.value}
                type="button"
                className={`parley-pill${statusFilter === filter.value ? " is-active" : ""}`}
                onClick={() => controller.setStatusFilter(filter.value)}
              >
                {filter.label}
              </button>
            ))}
          </div>

          <div className="parley-scope-toggle">
            {SCOPE_OPTIONS.map((option) => (
              <button
                key={option.value}
                type="button"
                className={`parley-scope-btn${sidebarScope === option.value ? " is-active" : ""}`}
                onClick={() => {
                  const previous = sidebarScope;
                  controller.setSidebarScope(option.value);
                  // Entering the vault scope eagerly re-syncs: on a fresh
                  // boot the store only holds lazily loaded per-file threads,
                  // so the vault view would otherwise show stale/empty until
                  // the manual Refresh is pressed.
                  if (option.value === "vault" && previous !== "vault") {
                    runRefresh();
                  }
                }}
              >
                {option.label}
              </button>
            ))}
          </div>
        </div>
      </div>

      <div className="parley-thread-list">
        {/* Composer for a not-yet-created thread. The fallback clause keeps an
            inline composer reachable in the sidebar once its file is no longer
            the active one, so it never gets orphaned. */}
        {pendingNewThread !== null &&
          (pendingNewThread.location === "sidebar" || activeFilePath !== pendingNewThread.filePath) && (
            <NewThreadComposer
              quote={pendingNewThread.quote}
              onSave={(body) => controller.savePendingNewThread(body)}
              onCancel={() => controller.cancelPendingNewThread()}
            />
          )}
        {sorted.length === 0 ? (
          <div className="parley-threads-empty">No threads match the current filter.</div>
        ) : (
          <>
            {unresolved.map((summary) => (
              <ThreadCard
                key={summary.thread.id}
                summary={summary}
                isSelected={summary.thread.id === selectedThreadId}
                controller={controller}
              />
            ))}
            {showResolvedSection && (
              <button
                type="button"
                className="parley-resolved-divider"
                aria-expanded={resolvedExpanded}
                onClick={() => setResolvedExpanded((value) => !value)}
              >
                <span>
                  {resolvedExpanded ? "▾" : "▸"} Resolved ({resolved.length})
                </span>
              </button>
            )}
            {showResolvedSection && resolvedExpanded &&
              resolved.map((summary) => (
                <ThreadCard
                  key={summary.thread.id}
                  summary={summary}
                  isSelected={summary.thread.id === selectedThreadId}
                  controller={controller}
                />
              ))}
          </>
        )}
      </div>

      <ReviewBatchBar controller={controller} />
    </div>
  );
}
