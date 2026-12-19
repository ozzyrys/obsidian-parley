import { beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import { Notice, type App, type PluginManifest } from "obsidian";
import { ParleyDaemonClient } from "../src/daemon/client";
import type * as ClientModule from "../src/daemon/client";
import type { ParleyEventSocketOptions } from "../src/daemon/events";
import ParleyPlugin from "../src/main";
import type {
  CommentThread,
  DomainEventEnvelopeDto,
  FileThreadsDocumentDto,
  PtySessionInfoDto,
  ReviewBatchManifestDto,
  RuntimeLockInfo,
  ThreadSummaryDto,
} from "../src/protocol";
import { Notice as MockNotice, TFile } from "./obsidianMock";

const { eventSockets } = vi.hoisted(() => ({
  eventSockets: [] as Array<{ options: ParleyEventSocketOptions; stopped: boolean }>,
}));

vi.mock("../src/terminal/TerminalView", () => ({
  PARLEY_TERMINAL_VIEW_TYPE: "parley-terminal-view",
  ParleyTerminalView: class {},
  AgentPresetSuggestModal: class {},
}));
vi.mock("../src/daemon/client", async (importOriginal) => {
  const actual = await importOriginal<typeof ClientModule>();
  return { ...actual, ParleyDaemonClient: { ensureRunning: vi.fn() } };
});
vi.mock("../src/daemon/events", () => ({
  ParleyEventSocket: class {
    stopped = false;
    constructor(readonly options: ParleyEventSocketOptions) {
      eventSockets.push(this);
    }
    start() {}
    stop() {
      this.stopped = true;
    }
  },
}));

const filePath = "notes/a.md";

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((complete) => {
    resolve = complete;
  });
  return { promise, resolve };
}

function session(id: string): PtySessionInfoDto {
  return {
    session_id: id,
    vault_id: "v_test",
    label: id,
    working_directory: "C:/vault",
    columns: 80,
    rows: 24,
    is_running: true,
    exit_code: null,
    created_at_utc: "2026-12-12T10:00:00Z",
    last_output_utc: null,
  };
}

function draftThread(overrides: Partial<CommentThread> = {}): CommentThread {
  return {
    id: "thr_a",
    status: "open",
    pending_state: "draft",
    active_batch_id: null,
    unread: false,
    created_at: "2026-12-12T10:00:00Z",
    updated_at: "2026-12-12T10:00:00Z",
    resolved_at: null,
    anchor: { kind: "file", status: "attached" },
    messages: [],
    suggestion: null,
    tags: [],
    ...overrides,
  };
}

function pendingThread(overrides: Partial<CommentThread> = {}): CommentThread {
  return draftThread({
    pending_state: "pending_agent",
    active_batch_id: "batch_1",
    ...overrides,
  });
}

function makeSummary(path: string, thread: CommentThread): ThreadSummaryDto {
  return {
    file_path: path,
    thread,
    surrounding_context: null,
    context_start_line: null,
    context_end_line: null,
    target_pty_session_id: null,
  };
}

function fileDoc(threads: readonly CommentThread[]): FileThreadsDocumentDto {
  return {
    schema_version: 1,
    file_path: filePath,
    file_sha256: null,
    updated_at: "2026-12-12T10:00:00Z",
    threads,
  };
}

function batchManifest(targetSessionId: string | null): ReviewBatchManifestDto {
  return {
    batch_id: "batch_1",
    vault_id: "v_test",
    vault_root: "C:/vault",
    target_pty_session_id: targetSessionId,
    handoff_prompt: "handoff",
    created_at_utc: "2026-12-12T10:00:00Z",
    items: [],
  };
}

interface FakeDaemonClient {
  readonly runtimeInfo: RuntimeLockInfo;
  readonly registerVault: Mock;
  readonly listPtySessions: Mock;
  readonly createPtySession: Mock;
  readonly createBatch: Mock;
  readonly getBatch: Mock;
  readonly unsendThread: Mock;
  readonly getThread: Mock;
  readonly listThreads: Mock;
  readonly setThreadUnread: Mock;
  readonly renameVaultPath: Mock;
  readonly getFileThreadsDocument: Mock;
  readonly wsProtocols: string[];
  readonly buildEventsWsUrl: Mock;
}

function makeClient(endpoints: { port?: number; token?: string } = {}): FakeDaemonClient {
  return {
    runtimeInfo: {
      protocol_version: 1,
      binary_version: "1.0.0",
      pid: 4242,
      host: "127.0.0.1",
      port: endpoints.port ?? 8080,
      token: endpoints.token ?? "tok_a",
      started_at_utc: "2026-12-12T10:00:00Z",
    },
    registerVault: vi.fn().mockResolvedValue({ vault_id: "v_test" }),
    listPtySessions: vi.fn().mockResolvedValue([]),
    createPtySession: vi.fn(),
    createBatch: vi.fn().mockResolvedValue(batchManifest(null)),
    getBatch: vi.fn(),
    unsendThread: vi.fn(),
    getThread: vi.fn(),
    listThreads: vi.fn().mockResolvedValue([]),
    setThreadUnread: vi.fn(),
    renameVaultPath: vi.fn().mockResolvedValue({ ok: true }),
    getFileThreadsDocument: vi.fn(),
    wsProtocols: [],
    buildEventsWsUrl: vi.fn().mockReturnValue("ws://events"),
  };
}

function createPlugin(workspaceOverrides: Record<string, unknown> = {}) {
  const app = {
    vault: {
      adapter: (new ParleyPlugin({} as App, {} as PluginManifest)).app.vault.adapter,
      getAbstractFileByPath: vi.fn().mockReturnValue(null),
    },
    workspace: {
      getLeavesOfType: vi.fn().mockReturnValue([]),
      getRightLeaf: vi.fn().mockReturnValue(null),
      revealLeaf: vi.fn(),
      ...workspaceOverrides,
    },
  } as unknown as App;
  const plugin = new ParleyPlugin(app, {} as PluginManifest);
  plugin.detectDaemonBinaryPath = () => "daemon.exe";
  return plugin;
}

function useClient(client: FakeDaemonClient) {
  vi.mocked(ParleyDaemonClient.ensureRunning).mockResolvedValue(
    client as unknown as ParleyDaemonClient,
  );
}

function envelope(event: string, overrides: Partial<DomainEventEnvelopeDto> = {}): DomainEventEnvelopeDto {
  return {
    seq: 1,
    timestamp_utc: "2026-12-12T10:00:00Z",
    vault_id: "v_test",
    event,
    file_path: null,
    thread_id: null,
    batch_id: null,
    payload: null,
    ...overrides,
  };
}

const NOTPENDING_409 =
  "Parley daemon POST /v1/vaults/v_test/threads/thr_a/unsend failed (409): not_pending";

beforeEach(() => {
  vi.clearAllMocks();
  eventSockets.length = 0;
  MockNotice.instances.length = 0;
});

describe("BUG-15 — 409 not_pending handling", () => {
  it("unsendThread refreshes silently when the daemon already reverted the thread to draft", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(new Error(NOTPENDING_409));
    client.getThread.mockResolvedValue(makeSummary(filePath, draftThread()));
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.unsendThread("thr_a");

      expect(client.getThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(plugin.store.getState().vaultThreadSummaries[0]?.thread.pending_state).toBe("draft");
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Unsend failed")),
      ).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("unsendThread surfaces a targeted Notice when the refreshed thread is not draft", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(new Error(NOTPENDING_409));
    client.getThread.mockResolvedValue(
      makeSummary(filePath, pendingThread({ pending_state: "answered" as CommentThread["pending_state"] })),
    );
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.unsendThread("thr_a");

      expect(client.getThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("no longer pending")),
      ).toBe(true);
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Unsend failed")),
      ).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("unsendThread still surfaces a Notice for non-409 failures", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/threads/thr_a/unsend failed (500): internal"),
    );
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.unsendThread("thr_a");
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Unsend failed")),
      ).toBe(true);
      expect(client.getThread).not.toHaveBeenCalled();
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread re-dispatches after a 409 when the thread is genuinely back in draft", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(new Error(NOTPENDING_409));
    client.getThread.mockResolvedValue(makeSummary(filePath, draftThread()));
    client.getBatch.mockResolvedValue(batchManifest("one"));
    client.createPtySession.mockResolvedValue(session("one"));
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.spawnSession();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.getThread).toHaveBeenCalledWith("v_test", "thr_a");
      // The refreshed draft thread is dispatched to its original live session.
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "one", true);
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Unsend failed")),
      ).toBe(false);
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Agent already replied")),
      ).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread never double-dispatches an already-answered thread", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(new Error(NOTPENDING_409));
    client.getThread.mockResolvedValue(
      makeSummary(filePath, pendingThread({ pending_state: "answered" as CommentThread["pending_state"] })),
    );
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.getThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(client.getBatch).not.toHaveBeenCalled();
      expect(client.createBatch).not.toHaveBeenCalled();
      expect(client.createPtySession).not.toHaveBeenCalled();
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Agent already replied")),
      ).toBe(true);
    } finally {
      plugin.onunload();
    }
  });
});

describe("§9.3 decision 3 — eager vault-wide refresh", () => {
  it("refreshAllThreads merges every thread without duplicate summaries", async () => {
    const client = makeClient();
    client.listThreads.mockResolvedValue([
      makeSummary(filePath, draftThread({ id: "thr_a" })),
      makeSummary(filePath, draftThread({ id: "thr_b" })),
    ]);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      // Vault is the default scope: connecting pulls a vault-wide snapshot.
      expect(client.listThreads).toHaveBeenCalledWith("v_test", { status: "all" });
      // A stale summary under an old path must relocate, not duplicate.
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));

      await plugin.refreshAllThreads();

      expect(client.listThreads).toHaveBeenCalledWith("v_test", { status: "all" });
      const summaries = plugin.store.getState().vaultThreadSummaries;
      expect(summaries.map((s) => s.thread.id).sort()).toEqual(["thr_a", "thr_b"]);
      expect(summaries.find((s) => s.thread.id === "thr_a")?.file_path).toBe(filePath);
      expect(plugin.store.getState().threadsByFile["notes/old.md"]).toBeUndefined();
      expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id).sort()).toEqual([
        "thr_a",
        "thr_b",
      ]);
    } finally {
      plugin.onunload();
    }
  });

  it("refreshAllThreads removes daemon-deleted threads and re-adds them when the snapshot re-includes them", async () => {
    const client = makeClient();
    const thrC = draftThread({ id: "thr_c" });
    client.listThreads
      // Boot-time vault sync (Vault is the default scope): harmless empty snapshot.
      .mockResolvedValueOnce([])
      // Refresh #1: thr_c absent from the snapshot → must be removed.
      .mockResolvedValueOnce([makeSummary(filePath, draftThread({ id: "thr_a" }))])
      // Refresh #2: thr_c re-included → re-added.
      .mockResolvedValueOnce([
        makeSummary(filePath, draftThread({ id: "thr_a" })),
        makeSummary(filePath, thrC),
      ]);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      // The store holds thr_a and thr_c (e.g. loaded before a daemon-side
      // delete whose event the plugin missed).
      plugin.store.getState().upsertThread(filePath, draftThread({ id: "thr_a" }));
      plugin.store.getState().upsertThread(filePath, thrC);

      // thr_c is absent from the snapshot: Refresh must REMOVE it (bucket + summary),
      // not leave a stale card that 404s on click.
      await plugin.refreshAllThreads();
      expect(plugin.store.getState().vaultThreadSummaries.map((s) => s.thread.id)).toEqual([
        "thr_a",
      ]);
      expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id)).toEqual(["thr_a"]);

      // A later snapshot that re-includes thr_c re-adds it.
      await plugin.refreshAllThreads();
      expect(
        plugin.store.getState().vaultThreadSummaries.map((s) => s.thread.id).sort(),
      ).toEqual(["thr_a", "thr_c"]);
      expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id).sort()).toEqual([
        "thr_a",
        "thr_c",
      ]);
    } finally {
      plugin.onunload();
    }
  });
});

describe("BUG-14 / MIN-PLG-4 — rename sync", () => {
  it("file.renamed replaces summaries AND per-file buckets from the daemon snapshot", async () => {
    const client = makeClient();
    client.listThreads.mockResolvedValue([makeSummary(filePath, draftThread({ id: "thr_a" }))]);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));

      eventSockets[0]!.options.onEvent?.(
        envelope("file.renamed", {
          file_path: "notes/old.md",
          payload: { old_path: "notes/old.md", new_path: filePath },
        }),
      );

      await vi.waitFor(() => {
        expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id)).toEqual([
          "thr_a",
        ]);
      });
      expect(plugin.store.getState().threadsByFile["notes/old.md"]).toBeUndefined();
      expect(plugin.store.getState().vaultThreadSummaries[0]?.file_path).toBe(filePath);
    } finally {
      plugin.onunload();
    }
  });

  it("onFileRenamed surfaces a non-404 rename failure and re-syncs the snapshot", async () => {
    const client = makeClient();
    client.renameVaultPath.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/files/rename failed (500): boom"),
    );
    // The daemon still tracks the thread under the old path (the rename never landed).
    client.listThreads.mockResolvedValue([
      makeSummary("notes/old.md", draftThread({ id: "thr_a" })),
    ]);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));
      plugin.store.getState().setActiveFilePath("notes/old.md");

      const target = plugin as unknown as {
        onFileRenamed(newPath: string, oldPath: string): Promise<void>;
      };
      await target.onFileRenamed(filePath, "notes/old.md");

      expect(client.renameVaultPath).toHaveBeenCalledWith("v_test", "notes/old.md", filePath);
      // The failure is surfaced (MIN-PLG-4: no silent orphan under the old path)…
      expect(
        MockNotice.instances.some((n) => String(n.message).includes("Rename sync failed")),
      ).toBe(true);
      // …and a snapshot re-sync runs so the orphan heals once the daemon is reachable.
      await vi.waitFor(() => {
        expect(client.listThreads).toHaveBeenCalledWith("v_test", { status: "all" });
      });
      // Local state never moved ahead of the daemon: the thread stays under the old path.
      expect(plugin.store.getState().threadsByFile["notes/old.md"]?.map((t) => t.id)).toEqual([
        "thr_a",
      ]);
      expect(plugin.store.getState().threadsByFile[filePath]).toBeUndefined();
      expect(plugin.store.getState().activeFilePath).toBe("notes/old.md");
      expect(plugin.store.getState().vaultThreadSummaries[0]?.file_path).toBe("notes/old.md");
    } finally {
      plugin.onunload();
    }
  });

  it("onFileRenamed stays silent for a never-tracked 404 (no orphan Notice, no re-sync)", async () => {
    const client = makeClient();
    client.renameVaultPath.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/files/rename failed (404): not_found"),
    );
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      // The connect-time vault sync (default scope) is not what this test pins:
      // isolate the rename-failure path below.
      client.listThreads.mockClear();
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));

      const target = plugin as unknown as {
        onFileRenamed(newPath: string, oldPath: string): Promise<void>;
      };
      await target.onFileRenamed(filePath, "notes/old.md");

      expect(client.renameVaultPath).toHaveBeenCalledWith("v_test", "notes/old.md", filePath);
      expect(MockNotice.instances).toHaveLength(0);
      expect(client.listThreads).not.toHaveBeenCalled();
      expect(plugin.store.getState().threadsByFile["notes/old.md"]?.map((t) => t.id)).toEqual([
        "thr_a",
      ]);
      expect(plugin.store.getState().threadsByFile[filePath]).toBeUndefined();
    } finally {
      plugin.onunload();
    }
  });

  it("onFileRenamed moves local state only after the daemon confirms", async () => {
    const client = makeClient();
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));
      plugin.store.getState().setActiveFilePath("notes/old.md");

      const target = plugin as unknown as {
        onFileRenamed(newPath: string, oldPath: string): Promise<void>;
      };
      await target.onFileRenamed(filePath, "notes/old.md");

      expect(client.renameVaultPath).toHaveBeenCalledWith("v_test", "notes/old.md", filePath);
      expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id)).toEqual(["thr_a"]);
      expect(plugin.store.getState().threadsByFile["notes/old.md"]).toBeUndefined();
      expect(plugin.store.getState().activeFilePath).toBe(filePath);
      expect(plugin.store.getState().vaultThreadSummaries[0]?.file_path).toBe(filePath);
      expect(MockNotice.instances).toHaveLength(0);
    } finally {
      plugin.onunload();
    }
  });
});

describe("thread.deleted divergence (slice-6 P3)", () => {
  it("removes a thread cached under a divergent path from bucket AND summaries", async () => {
    const client = makeClient();
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      // Thread cached under the client-relative path; the delete event carries
      // the daemon's canonical path (divergence).
      plugin.store.getState().upsertThread("notes/client.md", draftThread({ id: "thr_a" }));

      eventSockets[0]!.options.onEvent?.(
        envelope("thread.deleted", {
          thread_id: "thr_a",
          file_path: "notes/daemon-canonical.md",
        }),
      );

      await vi.waitFor(() => {
        expect(plugin.store.getState().vaultThreadSummaries).toEqual([]);
      });
      expect(plugin.store.getState().threadsByFile["notes/client.md"]).toEqual([]);
    } finally {
      plugin.onunload();
    }
  });
});

describe("MIN-PLG-9 — markThreadRead in-flight dedupe", () => {
  it("collapses concurrent markThreadRead calls for one thread into one request", async () => {
    const client = makeClient();
    const unreadThread = draftThread({ unread: true });
    const gate = deferred<ThreadSummaryDto>();
    client.setThreadUnread.mockReturnValue(gate.promise);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, unreadThread);

      const first = plugin.markThreadRead(filePath, "thr_a");
      // The store still reads unread while the request is in flight; a second
      // call (rapid deselect/reselect) must not fire a duplicate request.
      plugin.markThreadRead(filePath, "thr_a");

      await vi.waitFor(() => {
        expect(client.setThreadUnread).toHaveBeenCalledTimes(1);
      });
      gate.resolve(makeSummary(filePath, { ...unreadThread, unread: false }));
      await first;

      expect(client.setThreadUnread).toHaveBeenCalledTimes(1);
      expect(plugin.store.getState().vaultThreadSummaries[0]?.thread.unread).toBe(false);
    } finally {
      plugin.onunload();
    }
  });
});

describe("BUG-13 — reconnect escalation and seq-gap resync", () => {
  it("keeps retrying the same endpoint when escalation finds no daemon restart", async () => {
    const client = makeClient({ port: 8080, token: "tok_a" });
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      expect(eventSockets).toHaveLength(1);

      eventSockets[0]!.options.onReconnectEscalate?.(3);
      await vi.waitFor(() => {
        expect(ParleyDaemonClient.ensureRunning).toHaveBeenCalledTimes(2);
      });

      // Same endpoint ⇒ transient unreachability: no client/socket rebuild.
      expect(eventSockets).toHaveLength(1);
      expect(plugin.getClient()).toBe(client);
    } finally {
      plugin.onunload();
    }
  });

  it("suppresses a second escalation while the first is still in flight", async () => {
    const client = makeClient({ port: 8080, token: "tok_a" });
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      expect(eventSockets).toHaveLength(1);

      // The first escalation's ensureRunning stays pending (against a dead
      // daemon the spawn + health wait takes seconds); a second trigger while
      // it is in flight must not double-spawn.
      const gate = deferred<ParleyDaemonClient>();
      vi.mocked(ParleyDaemonClient.ensureRunning).mockReturnValue(gate.promise);

      eventSockets[0]!.options.onReconnectEscalate?.(3);
      eventSockets[0]!.options.onReconnectEscalate?.(3);

      await vi.waitFor(() => {
        // 1 connect + 1 escalation; the suppressed second never reaches ensureRunning.
        expect(ParleyDaemonClient.ensureRunning).toHaveBeenCalledTimes(2);
      });

      gate.resolve(client as unknown as ParleyDaemonClient);
      // Awaiting the gate promise queues the test AFTER the first escalation's
      // continuation (registered first), so its in-flight flag has reset by now.
      await gate.promise;
      expect(ParleyDaemonClient.ensureRunning).toHaveBeenCalledTimes(2);
      expect(eventSockets).toHaveLength(1);

      // The in-flight flag resets once the first escalation settles: a later
      // trigger runs again.
      eventSockets[0]!.options.onReconnectEscalate?.(3);
      await vi.waitFor(() => {
        expect(ParleyDaemonClient.ensureRunning).toHaveBeenCalledTimes(3);
      });
    } finally {
      plugin.onunload();
    }
  });

  it("rebuilds client and socket when escalation finds a restarted daemon", async () => {
    const oldClient = makeClient({ port: 8080, token: "tok_a" });
    const newClient = makeClient({ port: 9090, token: "tok_b" });
    vi.mocked(ParleyDaemonClient.ensureRunning)
      .mockResolvedValueOnce(oldClient as unknown as ParleyDaemonClient)
      .mockResolvedValue(newClient as unknown as ParleyDaemonClient);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      expect(eventSockets).toHaveLength(1);

      eventSockets[0]!.options.onReconnectEscalate?.(3);
      await vi.waitFor(() => {
        expect(eventSockets).toHaveLength(2);
      });

      expect(plugin.getClient()).toBe(newClient);
      expect(newClient.registerVault).toHaveBeenCalled();
      expect(eventSockets[0]!.stopped).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("resyncs the vault snapshot over REST after a seq gap", async () => {
    const client = makeClient();
    client.listThreads.mockResolvedValue([makeSummary(filePath, draftThread({ id: "thr_b" }))]);
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread("notes/old.md", draftThread({ id: "thr_a" }));

      eventSockets[0]!.options.onSeqGap?.(9);

      await vi.waitFor(() => {
        expect(client.listThreads).toHaveBeenCalledWith("v_test", { status: "all" });
      });
      await vi.waitFor(() => {
        expect(plugin.store.getState().vaultThreadSummaries.map((s) => s.thread.id)).toEqual([
          "thr_b",
        ]);
      });
      expect(plugin.store.getState().threadsByFile["notes/old.md"]).toBeUndefined();
    } finally {
      plugin.onunload();
    }
  });
});

describe("NIT-PLG-3 — navigation fetch coalescing", () => {
  it("runs one getFileThreadsDocument for concurrent file-open/leaf-change events", async () => {
    const client = makeClient();
    client.getFileThreadsDocument.mockResolvedValue(fileDoc([draftThread()]));
    useClient(client);
    const plugin = createPlugin({ getActiveFile: () => new TFile(filePath) });
    try {
      await plugin.reconnectDaemonAndSync();

      const target = plugin as unknown as { onActiveFileChanged(): Promise<void> };
      await Promise.all([target.onActiveFileChanged(), target.onActiveFileChanged()]);

      expect(client.getFileThreadsDocument).toHaveBeenCalledTimes(1);
      expect(plugin.store.getState().threadsByFile[filePath]?.map((t) => t.id)).toEqual(["thr_a"]);
    } finally {
      plugin.onunload();
    }
  });
});