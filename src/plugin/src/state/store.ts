import { createStore, type StoreApi } from "zustand/vanilla";
import type {
  CommentThread,
  PtySessionChangedPayloadDto,
  PtySessionInfoDto,
  SkillInstallStatusDto,
  ThreadAnchor,
  ThreadSummaryDto,
} from "../protocol";
import { normalizeTags } from "../tags";

export type DaemonConnectionStatus = "disconnected" | "connecting" | "connected" | "error";
export type SidebarScope = "active_file" | "vault";
export type StatusFilter = "open" | "drafts" | "pending_agent" | "unread" | "all";
export type SortOrder = "updated_desc" | "updated_asc" | "document";

export interface StagedDrafts {
  readonly items: readonly ThreadSummaryDto[];
  readonly fileCount: number;
}

/**
 * Client-side state for a thread that does not exist yet. Comment triggers
 * set this instead of calling the daemon; the thread is created only when
 * the composer's body is saved, and this is cleared on save or cancel.
 */
export interface PendingNewThread {
  readonly filePath: string;
  readonly anchor: ThreadAnchor | null;
  readonly quote: string | null;
  readonly location: "sidebar" | "inline" | "image";
}

export interface ParleyClientState {
  readonly connected: boolean;
  readonly connectionStatus: DaemonConnectionStatus;
  readonly connectionError: string | null;
  readonly vaultId: string | null;
  readonly lastEventSeq: number | null;
  readonly ptySessions: readonly PtySessionInfoDto[];
  readonly activePtySessionId: string | null;
  readonly threadsByFile: Readonly<Record<string, readonly CommentThread[]>>;
  readonly vaultThreadSummaries: readonly ThreadSummaryDto[];
  readonly activeFilePath: string | null;
  readonly selectedThreadId: string | null;
  readonly pendingNewThread: PendingNewThread | null;
  readonly dispatchingThreadIds: Readonly<Record<string, true>>;
  readonly sidebarScope: SidebarScope;
  readonly statusFilter: StatusFilter;
  readonly searchQuery: string;
  readonly selectedTags: readonly string[];
  readonly excludedTags: readonly string[];
  readonly sortOrder: SortOrder;
  readonly groupByFile: boolean;
  readonly autosyncOpenThreads: boolean;
  /** Transient image-region selection toggle (sidebar header button); never persisted. */
  readonly imageSelectionMode: boolean;
  readonly excludedDraftIds: Readonly<Record<string, true>>;
  readonly skillStatus: SkillInstallStatusDto | null;
  setConnection(connected: boolean, vaultId: string | null): void;
  setConnectionStatus(status: DaemonConnectionStatus, errorMessage?: string | null): void;
  setLastEventSeq(seq: number): void;
  setFileThreads(filePath: string, threads: readonly CommentThread[]): void;
  replaceThreadsByFile(fileThreads: Readonly<Record<string, readonly CommentThread[]>>): void;
  setPtySessions(sessions: readonly PtySessionInfoDto[]): void;
  upsertPtySession(session: PtySessionInfoDto, activate?: boolean): void;
  refreshPtySession(session: PtySessionInfoDto): void;
  applyPtySessionChanged(change: PtySessionChangedPayloadDto): boolean;
  markPtySessionExited(sessionId: string, exitCode: number | null): void;
  removePtySession(sessionId: string): void;
  setActivePtySession(sessionId: string | null): void;
  setActiveFilePath(filePath: string | null): void;
  setSelectedThread(threadId: string | null): void;
  setPendingNewThread(pending: PendingNewThread): void;
  clearPendingNewThread(): void;
  markThreadDispatching(threadId: string): void;
  clearThreadDispatching(threadId: string): void;
  setSidebarScope(scope: SidebarScope): void;
  setStatusFilter(filter: StatusFilter): void;
  setSearchQuery(query: string): void;
  setSelectedTags(tags: readonly string[]): void;
  setExcludedTags(tags: readonly string[]): void;
  setTagFilters(selectedTags: readonly string[], excludedTags: readonly string[]): void;
  setSortOrder(order: SortOrder): void;
  setGroupByFile(enabled: boolean): void;
  setAutosyncOpenThreads(enabled: boolean): void;
  setImageSelectionMode(enabled: boolean): void;
  toggleDraftStaged(threadId: string, staged?: boolean): void;
  setVaultThreadSummaries(summaries: readonly ThreadSummaryDto[]): void;
  upsertThread(filePath: string, thread: CommentThread): void;
  removeThreadById(threadId: string, filePath?: string): void;
  clearExcludeOnDispatch(threadIds: readonly string[]): void;
  setSkillStatus(status: SkillInstallStatusDto | null): void;
}

export type ParleyStore = StoreApi<ParleyClientState>;

export function createParleyStore(): ParleyStore {
  return createStore<ParleyClientState>((set, get) => ({
    connected: false,
    connectionStatus: "disconnected",
    connectionError: null,
    vaultId: null,
    lastEventSeq: null,
    ptySessions: [],
    activePtySessionId: null,
    threadsByFile: {},
    vaultThreadSummaries: [],
    activeFilePath: null,
    selectedThreadId: null,
    pendingNewThread: null,
    dispatchingThreadIds: {},
    sidebarScope: "vault",
    statusFilter: "open",
    searchQuery: "",
    selectedTags: [],
    excludedTags: [],
    sortOrder: "updated_desc",
    groupByFile: false,
    autosyncOpenThreads: false,
    imageSelectionMode: false,
    excludedDraftIds: {},
    skillStatus: null,
    setConnection: (connected, vaultId) =>
      set({
        connected,
        vaultId,
        connectionStatus: connected ? "connected" : "disconnected",
        connectionError: connected ? null : get().connectionError,
      }),
    setConnectionStatus: (status, errorMessage = null) =>
      set({
        connectionStatus: status,
        connected: status === "connected",
        connectionError: errorMessage,
      }),
    setLastEventSeq: (seq) => set({ lastEventSeq: seq }),
    setFileThreads: (filePath, threads) =>
      set((prev) => ({
        threadsByFile: {
          ...prev.threadsByFile,
          [filePath]: threads,
        },
      })),
    replaceThreadsByFile: (fileThreads) => set({ threadsByFile: { ...fileThreads } }),
    setPtySessions: (sessions) =>
      set((prev) => {
        const ordered = [...sessions].sort((a, b) =>
          a.created_at_utc.localeCompare(b.created_at_utc),
        );
        const activeStillPresent =
          prev.activePtySessionId !== null &&
          ordered.some((s) => s.session_id === prev.activePtySessionId);
        const fallbackRunning = ordered.find((s) => s.is_running)?.session_id ?? null;
        const fallbackAny = ordered[0]?.session_id ?? null;
        return {
          ptySessions: ordered,
          activePtySessionId: activeStillPresent
            ? prev.activePtySessionId
            : (fallbackRunning ?? fallbackAny),
        };
      }),
    upsertPtySession: (session, activate = false) =>
      set((prev) => {
        const existingIndex = prev.ptySessions.findIndex(
          (s) => s.session_id === session.session_id,
        );
        const nextList =
          existingIndex >= 0
            ? prev.ptySessions.map((item, idx) => (idx === existingIndex ? session : item))
            : [...prev.ptySessions, session];
        return {
          ptySessions: nextList,
          activePtySessionId: activate
            ? session.session_id
            : (prev.activePtySessionId ?? session.session_id),
        };
      }),
    refreshPtySession: (session) =>
      set((prev) => {
        const existingIndex = prev.ptySessions.findIndex(
          (s) => s.session_id === session.session_id,
        );
        if (existingIndex < 0) {
          return { ptySessions: [...prev.ptySessions, session] };
        }
        return {
          ptySessions: prev.ptySessions.map((item, idx) =>
            idx === existingIndex ? session : item,
          ),
        };
      }),
    applyPtySessionChanged: (change) => {
      const prev = get();
      const idx = prev.ptySessions.findIndex((s) => s.session_id === change.session_id);
      if (idx < 0) {
        return false;
      }
      const existing = prev.ptySessions[idx];
      if (!existing) {
        return false;
      }
      const updated: PtySessionInfoDto =
        change.state === "exited"
          ? {
              ...existing,
              is_running: false,
              exit_code: change.exit_code ?? existing.exit_code ?? null,
            }
          : {
              ...existing,
              is_running: true,
              exit_code: null,
            };
      const nextList = prev.ptySessions.map((item, i) => (i === idx ? updated : item));
      set({ ptySessions: nextList });
      return true;
    },
    markPtySessionExited: (sessionId, exitCode) => {
      set((prev) => {
        const idx = prev.ptySessions.findIndex((s) => s.session_id === sessionId);
        if (idx < 0) {
          return prev;
        }
        const existing = prev.ptySessions[idx];
        if (!existing) {
          return prev;
        }
        const updated: PtySessionInfoDto = {
          ...existing,
          is_running: false,
          exit_code: exitCode,
        };
        return {
          ptySessions: prev.ptySessions.map((item, i) => (i === idx ? updated : item)),
        };
      });
    },
    removePtySession: (sessionId) =>
      set((prev) => {
        const idx = prev.ptySessions.findIndex((s) => s.session_id === sessionId);
        if (idx < 0) {
          return prev;
        }
        const remaining = prev.ptySessions.filter((s) => s.session_id !== sessionId);
        let nextActive = prev.activePtySessionId;
        if (prev.activePtySessionId === sessionId) {
          const neighbor = remaining[Math.min(idx, remaining.length - 1)];
          nextActive = neighbor?.session_id ?? null;
        }
        return {
          ptySessions: remaining,
          activePtySessionId: nextActive,
        };
      }),
    setActivePtySession: (sessionId) => set({ activePtySessionId: sessionId }),
    setActiveFilePath: (filePath) => set({ activeFilePath: filePath }),
    setSelectedThread: (threadId) => set({ selectedThreadId: threadId }),
    setPendingNewThread: (pending) => set({ pendingNewThread: pending }),
    clearPendingNewThread: () => set({ pendingNewThread: null }),
    markThreadDispatching: (threadId) =>
      set((prev) => ({
        dispatchingThreadIds: { ...prev.dispatchingThreadIds, [threadId]: true },
      })),
    clearThreadDispatching: (threadId) =>
      set((prev) => {
        if (!(threadId in prev.dispatchingThreadIds)) {
          return prev;
        }
        const next = { ...prev.dispatchingThreadIds };
        delete next[threadId];
        return { dispatchingThreadIds: next };
      }),
    setSidebarScope: (scope) => set({ sidebarScope: scope }),
    setStatusFilter: (filter) => set({ statusFilter: filter }),
    setAutosyncOpenThreads: (enabled) => set({ autosyncOpenThreads: enabled }),
    setSearchQuery: (query) => set({ searchQuery: query }),
    setSelectedTags: (tags) =>
      set((prev) => {
        const nextSelected = normalizeTags(tags);
        const nextExcluded = prev.excludedTags.filter((t) => !nextSelected.includes(t));
        return { selectedTags: nextSelected, excludedTags: nextExcluded };
      }),
    setExcludedTags: (tags) =>
      set((prev) => {
        const nextExcluded = normalizeTags(tags);
        const nextSelected = prev.selectedTags.filter((t) => !nextExcluded.includes(t));
        return { selectedTags: nextSelected, excludedTags: nextExcluded };
      }),
    setTagFilters: (selectedTags, excludedTags) => {
      const nextSelected = normalizeTags(selectedTags);
      const nextExcluded = normalizeTags(excludedTags).filter((t) => !nextSelected.includes(t));
      set({ selectedTags: nextSelected, excludedTags: nextExcluded });
    },
    setSortOrder: (order) => set({ sortOrder: order }),
    setGroupByFile: (enabled) => set({ groupByFile: enabled }),
    setImageSelectionMode: (enabled) => set({ imageSelectionMode: enabled }),
    toggleDraftStaged: (threadId, staged) =>
      set((prev) => {
        const excluded = { ...prev.excludedDraftIds };
        const isStaged = staged === undefined ? threadId in excluded : staged;
        if (isStaged) {
          delete excluded[threadId];
        } else {
          excluded[threadId] = true;
        }
        return { excludedDraftIds: excluded };
      }),
    setVaultThreadSummaries: (summaries) => set({ vaultThreadSummaries: summaries }),
    upsertThread: (filePath, thread) =>
      set((prev) => {
        const currentFileThreads = prev.threadsByFile[filePath] ?? [];
        const idx = currentFileThreads.findIndex((t) => t.id === thread.id);
        const nextFileThreads =
          idx >= 0
            ? currentFileThreads.map((t, i) => (i === idx ? thread : t))
            : [...currentFileThreads, thread];

        // Match on thread.id ALONE (BUG-14): the daemon is the source of truth
        // for file paths. A thread reported under a different path (canonical vs
        // client-relative divergence) must relocate — updating its summary's
        // file_path and evicting the stale per-file bucket entry — instead of
        // appending a duplicate summary (duplicate sidebar cards, double-counted
        // drafts, stale inline-card pick).
        const existingSummary = prev.vaultThreadSummaries.find(
          (s) => s.thread.id === thread.id,
        );
        const nextSummaries = existingSummary
          ? prev.vaultThreadSummaries.map((s) =>
              s === existingSummary ? { ...s, file_path: filePath, thread } : s,
            )
          : [
              ...prev.vaultThreadSummaries,
              {
                file_path: filePath,
                thread,
                surrounding_context: null,
                context_start_line: null,
                context_end_line: null,
                target_pty_session_id: null,
              },
            ];

        const threadsByFile: Record<string, readonly CommentThread[]> = {
          ...prev.threadsByFile,
          [filePath]: nextFileThreads,
        };
        if (existingSummary !== undefined && existingSummary.file_path !== filePath) {
          const staleBucket = threadsByFile[existingSummary.file_path];
          if (staleBucket !== undefined) {
            const evicted = staleBucket.filter((t) => t.id !== thread.id);
            if (evicted.length === 0) {
              delete threadsByFile[existingSummary.file_path];
            } else {
              threadsByFile[existingSummary.file_path] = evicted;
            }
          }
        }

        return {
          threadsByFile,
          vaultThreadSummaries: nextSummaries,
        };
      }),
    removeThreadById: (threadId, filePath) =>
      set((prev) => {
        const fileMap = { ...prev.threadsByFile };
        // Without a file path, scan every bucket: the thread may live under a
        // different path than the event's (daemon-canonical vs client-relative).
        const bucketPaths = filePath !== undefined ? [filePath] : Object.keys(fileMap);
        for (const path of bucketPaths) {
          const bucket = fileMap[path];
          if (bucket === undefined) {
            continue;
          }
          const filtered = bucket.filter((t) => t.id !== threadId);
          if (filtered.length !== bucket.length) {
            fileMap[path] = filtered;
          }
        }
        return {
          threadsByFile: fileMap,
          vaultThreadSummaries: prev.vaultThreadSummaries.filter(
            (s) =>
              s.thread.id !== threadId ||
              (filePath !== undefined && s.file_path !== filePath),
          ),
          selectedThreadId:
            prev.selectedThreadId === threadId ? null : prev.selectedThreadId,
        };
      }),
    clearExcludeOnDispatch: (threadIds) =>
      set((prev) => {
        const excluded = { ...prev.excludedDraftIds };
        for (const id of threadIds) {
          delete excluded[id];
        }
        return { excludedDraftIds: excluded };
      }),
    setSkillStatus: (status) => set({ skillStatus: status }),
  }));
}

export interface StagedDraftsInput {
  readonly summaries: readonly ThreadSummaryDto[];
  readonly excludedDraftIds: Readonly<Record<string, true>>;
}

/** Pure form so React components can memoize over stable state slices. */
export function stageDrafts(input: StagedDraftsInput): StagedDrafts {
  const items = input.summaries.filter(
    (s) =>
      s.thread.pending_state === "draft" &&
      s.thread.status === "open" &&
      input.excludedDraftIds[s.thread.id] !== true,
  );
  const fileSet = new Set(items.map((s) => s.file_path));
  return { items, fileCount: fileSet.size };
}

export function selectStagedDrafts(state: ParleyClientState): StagedDrafts {
  return stageDrafts({
    summaries: state.vaultThreadSummaries,
    excludedDraftIds: state.excludedDraftIds,
  });
}

export interface FilteredThreadsInput {
  readonly summaries: readonly ThreadSummaryDto[];
  readonly sidebarScope: SidebarScope;
  readonly activeFilePath: string | null;
  readonly statusFilter: StatusFilter;
  readonly searchQuery?: string;
  readonly selectedTags?: readonly string[];
  readonly excludedTags?: readonly string[];
}

function matchesStatus(s: ThreadSummaryDto, filter: StatusFilter): boolean {
  switch (filter) {
    case "open": return s.thread.status === "open";
    case "drafts": return s.thread.pending_state === "draft" && s.thread.status === "open";
    case "pending_agent": return s.thread.pending_state === "pending_agent" && s.thread.status === "open";
    case "unread": return s.thread.unread && s.thread.status === "open";
    case "all": return true;
  }
}

function anchorText(s: ThreadSummaryDto): string {
  const a = s.thread.anchor;
  if (a.kind === "markdown_text") return `${a.exact} ${a.current_text} ${a.prefix} ${a.suffix}`;
  if (a.kind === "excalidraw_elements") return a.text_preview ?? "";
  return "";
}

export function matchesSearch(s: ThreadSummaryDto, query: string): boolean {
  const q = query.trim().toLowerCase();
  if (!q) return true;
  const haystack = [
    anchorText(s), s.file_path, ...(s.thread.tags ?? []),
    ...s.thread.messages.flatMap((m) => [m.author_name, m.body]),
  ].join("\n").toLowerCase();
  return haystack.includes(q);
}

/** Scope + status + search, WITHOUT tag filter (for tag derivation). */
export function filterSummariesPreTag(input: FilteredThreadsInput): readonly ThreadSummaryDto[] {
  const source = input.sidebarScope === "active_file" && input.activeFilePath !== null
    ? input.summaries.filter((s) => s.file_path === input.activeFilePath) : input.summaries;
  return source.filter((s) => matchesStatus(s, input.statusFilter) && matchesSearch(s, input.searchQuery ?? ""));
}

/** Pure form so React components can memoize over stable state slices. */
export function filterSummaries(input: FilteredThreadsInput): readonly ThreadSummaryDto[] {
  const preTag = filterSummariesPreTag(input);
  const selected = input.selectedTags ?? [];
  const excluded = input.excludedTags ?? [];
  if (selected.length === 0 && excluded.length === 0) return preTag;
  return preTag.filter((s) => {
    const tags = s.thread.tags ?? [];
    if (selected.length > 0 && !tags.some((t) => selected.includes(t))) return false;
    if (excluded.length > 0 && tags.some((t) => excluded.includes(t))) return false;
    return true;
  });
}

export function selectFilteredThreads(state: ParleyClientState): readonly ThreadSummaryDto[] {
  return filterSummaries({
    summaries: state.vaultThreadSummaries,
    sidebarScope: state.sidebarScope,
    activeFilePath: state.activeFilePath,
    statusFilter: state.statusFilter,
    searchQuery: state.searchQuery,
    selectedTags: state.selectedTags,
    excludedTags: state.excludedTags,
  });
}

export function sortSummaries(summaries: readonly ThreadSummaryDto[], order: SortOrder): readonly ThreadSummaryDto[] {
  if (order === "document") return sortByDocumentOrderImpl(summaries);
  const dir = order === "updated_asc" ? 1 : -1;
  return [...summaries].sort((a, b) => {
    const c = a.thread.updated_at.localeCompare(b.thread.updated_at);
    if (c !== 0) return c * dir;
    const created = a.thread.created_at.localeCompare(b.thread.created_at);
    if (created !== 0) return created;
    return a.thread.id.localeCompare(b.thread.id);
  });
}

function sortByDocumentOrderImpl(summaries: readonly ThreadSummaryDto[]): readonly ThreadSummaryDto[] {
  const noOffset = Number.MAX_SAFE_INTEGER;
  return [...summaries].sort((a, b) => {
    if (a.file_path !== b.file_path) return a.file_path < b.file_path ? -1 : 1;
    const offsetOf = (s: ThreadSummaryDto): number => s.thread.anchor.kind === "markdown_text" ? s.thread.anchor.start_offset : noOffset;
    const d = offsetOf(a) - offsetOf(b);
    if (d !== 0) return d;
    return a.thread.created_at.localeCompare(b.thread.created_at);
  });
}


export interface TagCount { readonly tag: string; readonly count: number; }

/** Frequency-desc then alphabetical, from pre-tag-filtered summaries. */
export function deriveTagCounts(summaries: readonly ThreadSummaryDto[]): TagCount[] {
  const counts = new Map<string, number>();
  for (const s of summaries) for (const t of s.thread.tags ?? []) counts.set(t, (counts.get(t) ?? 0) + 1);
  return [...counts.entries()].map(([tag, count]) => ({ tag, count }))
    .sort((a, b) => b.count - a.count || a.tag.localeCompare(b.tag));
}
