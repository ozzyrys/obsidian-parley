import { beforeEach, describe, expect, it, vi } from "vitest";
import { MarkdownView, Notice, type App, type PluginManifest } from "obsidian";
// The real obsidian.d.ts declares no TFile constructor; use the mock's typed
// class directly. The vitest alias resolves "obsidian" to this same module,
// so instance identity matches what main.tsx's `instanceof TFile` sees.
import { TFile } from "./obsidianMock";
import { ParleyDaemonClient } from "../src/daemon/client";
import type { ParleyEventSocketOptions } from "../src/daemon/events";
import ParleyPlugin from "../src/main";
import type { CommentThread, FileThreadsDocumentDto, PtySessionInfoDto, ReviewBatchManifestDto } from "../src/protocol";
import {
  DEFAULT_PARLEY_SETTINGS,
  type AgentDetectionResult,
  type AgentPreset,
  type ParleyPluginSettings,
} from "../src/settingsModel";

const { eventSockets } = vi.hoisted(() => ({
  eventSockets: [] as Array<{ options: ParleyEventSocketOptions; stopped: boolean }>,
}));

vi.mock("../src/terminal/TerminalView", () => ({
  PARLEY_TERMINAL_VIEW_TYPE: "parley-terminal-view",
  ParleyTerminalView: class {},
  AgentPresetSuggestModal: class {},
}));
vi.mock("../src/daemon/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../src/daemon/client")>();
  return { ...actual, ParleyDaemonClient: { ensureRunning: vi.fn() } };
});
vi.mock("../src/daemon/events", () => ({
  ParleyEventSocket: class {
    stopped = false;
    constructor(readonly options: ParleyEventSocketOptions) { eventSockets.push(this); }
    start() {}
    stop() { this.stopped = true; }
  },
}));

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((complete) => { resolve = complete; });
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
    created_at_utc: "2026-11-11T10:00:00Z",
    last_output_utc: null,
  };
}

function makeClient() {
  return {
    registerVault: vi.fn().mockResolvedValue({ vault_id: "v_test" }),
    listPtySessions: vi.fn().mockResolvedValue([]),
    listThreads: vi.fn().mockResolvedValue([]),
    createPtySession: vi.fn(),
    addComment: vi.fn(),
    updateComment: vi.fn(),
    deleteComment: vi.fn(),
    getFileThreadsDocument: vi.fn(),
    createThreadSummary: vi.fn(),
    createBatch: vi.fn(),
    unsendThread: vi.fn(),
    getBatch: vi.fn(),
    wsProtocols: [],
    buildEventsWsUrl: vi.fn().mockReturnValue("ws://events"),
  };
}

function createPlugin() {
  const plugin = new ParleyPlugin({} as App, {} as PluginManifest);
  plugin.detectDaemonBinaryPath = () => "daemon.exe";
  return plugin;
}

function useClient(client: ReturnType<typeof makeClient>) {
  vi.mocked(ParleyDaemonClient.ensureRunning).mockResolvedValue(client as unknown as ParleyDaemonClient);
}

beforeEach(() => {
  vi.clearAllMocks();
  eventSockets.length = 0;
});

describe("plugin daemon/session synchronization", () => {
  it("keeps concurrent spawns behind one complete initial session sync", async () => {
    const client = makeClient();
    const listed = deferred<void>();
    const initialSessions = deferred<PtySessionInfoDto[]>();
    client.listPtySessions.mockImplementationOnce(() => {
      listed.resolve();
      return initialSessions.promise;
    });
    client.createPtySession.mockResolvedValueOnce(session("one")).mockResolvedValueOnce(session("two"));
    useClient(client);
    const plugin = createPlugin();
    try {
      const first = plugin.spawnSession();
      const second = plugin.spawnSession();
      await listed.promise;
      expect(plugin.getClient()).toBeNull();
      expect(plugin.store.getState().connected).toBe(false);
      expect(client.createPtySession).not.toHaveBeenCalled();
      initialSessions.resolve([]);
      await Promise.all([first, second]);
      expect(ParleyDaemonClient.ensureRunning).toHaveBeenCalledTimes(1);
      expect(client.listPtySessions).toHaveBeenCalledTimes(1);
      expect(plugin.store.getState().ptySessions.map((item) => item.session_id)).toEqual(["one", "two"]);
    } finally {
      plugin.onunload();
    }
  });

  it("does not install an obsolete connection that finishes after manual reconnect", async () => {
    const oldClient = makeClient();
    const newClient = makeClient();
    const registrationEntered = deferred<void>();
    const oldRegistration = deferred<{ vault_id: string }>();
    oldClient.registerVault.mockImplementationOnce(() => {
      registrationEntered.resolve();
      return oldRegistration.promise;
    });
    newClient.createPtySession.mockResolvedValue(session("new"));
    vi.mocked(ParleyDaemonClient.ensureRunning)
      .mockResolvedValueOnce(oldClient as unknown as ParleyDaemonClient)
      .mockResolvedValueOnce(newClient as unknown as ParleyDaemonClient);
    const plugin = createPlugin();
    try {
      const spawn = plugin.spawnSession();
      await registrationEntered.promise;
      await plugin.reconnectDaemonAndSync();
      oldRegistration.resolve({ vault_id: "v_old" });
      await spawn;
      expect(plugin.getClient()).toBe(newClient);
      expect(oldClient.listPtySessions).not.toHaveBeenCalled();
      expect(oldClient.createPtySession).not.toHaveBeenCalled();
      expect(newClient.createPtySession).toHaveBeenCalledTimes(1);
      expect(eventSockets).toHaveLength(1);
      expect(plugin.store.getState().ptySessions.map((item) => item.session_id)).toEqual(["new"]);
    } finally {
      plugin.onunload();
    }
  });

  it("coalesces refreshes and discards a snapshot overtaken by a new spawn", async () => {
    const client = makeClient();
    client.createPtySession.mockResolvedValueOnce(session("one")).mockResolvedValueOnce(session("two"));
    useClient(client);
    const plugin = createPlugin();
    let unsubscribe = () => {};
    try {
      await plugin.spawnSession();
      const refreshEntered = deferred<void>();
      const staleSessions = deferred<PtySessionInfoDto[]>();
      client.listPtySessions.mockImplementationOnce(() => {
        refreshEntered.resolve();
        return staleSessions.promise;
      });
      client.listPtySessions.mockResolvedValueOnce([session("one"), { ...session("two"), rows: 42 }]);
      const synced = new Promise<void>((resolve) => {
        unsubscribe = plugin.store.subscribe((state) => {
          if (state.ptySessions.some((item) => item.session_id === "two" && item.rows === 42)) resolve();
        });
      });
      eventSockets[0]!.options.onConnectionChange?.(true);
      eventSockets[0]!.options.onConnectionChange?.(true);
      await refreshEntered.promise;
      expect(client.listPtySessions).toHaveBeenCalledTimes(2);
      await plugin.spawnSession();
      staleSessions.resolve([session("one")]);
      await synced;
      expect(client.listPtySessions).toHaveBeenCalledTimes(3);
      expect(plugin.store.getState().ptySessions.map((item) => item.session_id)).toEqual(["one", "two"]);
    } finally {
      unsubscribe();
      plugin.onunload();
    }
  });

  it("re-dials the event socket with the new lifecycle when the setting changes", async () => {
    const client = makeClient();
    useClient(client);
    const plugin = createPlugin();
    try {
      await plugin.reconnectDaemonAndSync();
      expect(eventSockets).toHaveLength(1);
      eventSockets[0]!.options.buildUrl(null);
      expect(client.buildEventsWsUrl).toHaveBeenLastCalledWith("v_test", null, "drain");

      // The settings tab drives updates through applySettingsUpdate; stub the
      // persistence/detection legs the test harness does not provide.
      const internals = plugin as unknown as {
        saveData: (data: unknown) => Promise<void>;
        refreshAgentDetection: (
          presets?: readonly AgentPreset[],
        ) => Record<string, AgentDetectionResult>;
        applySettingsUpdate: (next: ParleyPluginSettings) => Promise<void>;
      };
      internals.saveData = async () => {};
      internals.refreshAgentDetection = () => ({});
      await internals.applySettingsUpdate({
        ...DEFAULT_PARLEY_SETTINGS,
        daemonLifecycle: "persistent",
      });

      expect(eventSockets).toHaveLength(2);
      expect(eventSockets[0]!.stopped).toBe(true);
      eventSockets[1]!.options.buildUrl(null);
      expect(client.buildEventsWsUrl).toHaveBeenLastCalledWith("v_test", null, "persistent");
    } finally {
      plugin.onunload();
    }
  });
});

// The vitest alias swaps in tests/obsidianMock.ts, whose Notice exposes
// `instances`; the real obsidian types (used by tsc) do not.
const mockNotices = Notice as unknown as { instances: Array<{ message?: unknown }> };

describe("draft comment editing and thread batch send", () => {
  const filePath = "notes/a.md";

  function draftMessage(body: string) {
    return {
      id: "cmt_1",
      role: "user" as const,
      author_name: "me",
      body,
      delivery_state: "draft" as const,
      batch_id: null,
      created_at: "2026-01-01T00:00:00Z",
    };
  }

  function draftThread(overrides: Partial<CommentThread> = {}): CommentThread {
    return {
      id: "thr_a",
      status: "open",
      pending_state: "draft",
      active_batch_id: null,
      unread: false,
      created_at: "2026-01-01T00:00:00Z",
      updated_at: "2026-01-01T00:00:00Z",
      resolved_at: null,
      anchor: { kind: "file", status: "attached" },
      messages: [draftMessage("original draft")],
      suggestion: null,
      tags: [],
      ...overrides,
    };
  }

  function summaryOf(thread: CommentThread) {
    return {
      file_path: filePath,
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
      updated_at: "2026-01-01T00:00:00Z",
      threads,
    };
  }

  function sentMessage(body: string) {
    return {
      id: "cmt_1",
      role: "user" as const,
      author_name: "me",
      body,
      delivery_state: "sent" as const,
      batch_id: "batch_1",
      created_at: "2026-01-01T00:00:00Z",
    };
  }

  function pendingThread(overrides: Partial<CommentThread> = {}): CommentThread {
    return draftThread({
      pending_state: "pending_agent",
      active_batch_id: "batch_1",
      messages: [sentMessage("original")],
      ...overrides,
    });
  }

  function batchManifest(
    overrides: Partial<ReviewBatchManifestDto> = {},
  ): ReviewBatchManifestDto {
    return {
      batch_id: "batch_1",
      vault_id: "v_test",
      vault_root: "C:/vault",
      target_pty_session_id: null,
      handoff_prompt: "handoff",
      created_at_utc: "2026-01-01T00:00:00Z",
      items: [],
      ...overrides,
    };
  }

  function createConnectedPlugin(client: ReturnType<typeof makeClient>) {
    useClient(client);
    // runDispatchBatch activates the terminal view; the mock workspace has none.
    const app = {
      workspace: {
        getLeavesOfType: () => [],
        getRightLeaf: () => null,
        revealLeaf: async () => {},
      },
    } as unknown as App;
    const plugin = new ParleyPlugin(app, {} as PluginManifest);
    plugin.detectDaemonBinaryPath = () => "daemon.exe";
    return plugin;
  }

  beforeEach(() => {
    mockNotices.instances.length = 0;
  });

  it("createThread posts without a body so the daemon creates an empty thread", async () => {
    const client = makeClient();
    client.createThreadSummary.mockResolvedValue(
      summaryOf(draftThread({ messages: [], pending_state: "idle" })),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      const target = plugin as unknown as { createThread(filePath: string): Promise<void> };
      await target.createThread(filePath);
      expect(client.createThreadSummary).toHaveBeenCalledWith("v_test", {
        file_path: filePath,
        anchor: undefined,
      });
      const stored = plugin.store.getState().threadsByFile[filePath]?.[0];
      expect(stored?.id).toBe("thr_a");
      expect(stored?.messages).toEqual([]);
    } finally {
      plugin.onunload();
    }
  });

  it("savePendingNewThread posts the composer body, upserts the thread, and clears pending", async () => {
    const client = makeClient();
    client.createThreadSummary.mockResolvedValue(
      summaryOf(draftThread({ messages: [draftMessage("first message")], pending_state: "idle" })),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: { kind: "file", status: "attached" },
        quote: null,
        location: "sidebar",
      });

      await plugin.savePendingNewThread("first message");

      expect(client.createThreadSummary).toHaveBeenCalledWith("v_test", {
        file_path: filePath,
        anchor: { kind: "file", status: "attached" },
        body: "first message",
      });
      const stored = plugin.store.getState().threadsByFile[filePath]?.[0];
      expect(stored?.id).toBe("thr_a");
      expect(plugin.store.getState().pendingNewThread).toBeNull();
      // Sidebar-located save selects the new thread in the list.
      expect(plugin.store.getState().selectedThreadId).toBe("thr_a");
    } finally {
      plugin.onunload();
    }
  });

  it("savePendingNewThread keeps the composer open when creation fails", async () => {
    const client = makeClient();
    client.createThreadSummary.mockRejectedValue(new Error("boom"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: null,
        quote: null,
        location: "sidebar",
      });

      await expect(plugin.savePendingNewThread("hello")).resolves.toBeUndefined();

      expect(plugin.store.getState().pendingNewThread).not.toBeNull();
      expect(plugin.store.getState().threadsByFile[filePath]).toBeUndefined();
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Create thread failed"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("cancelPendingNewThread clears pending without calling the daemon", async () => {
    const client = makeClient();
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: null,
        quote: null,
        location: "sidebar",
      });

      plugin.cancelPendingNewThread();

      expect(plugin.store.getState().pendingNewThread).toBeNull();
      expect(client.createThreadSummary).not.toHaveBeenCalled();
    } finally {
      plugin.onunload();
    }
  });

  it("image pending: save success and cancel disarm the image selection toggle", async () => {
    const client = makeClient();
    client.createThreadSummary.mockResolvedValue(
      summaryOf(draftThread({ messages: [draftMessage("region note")], pending_state: "idle" })),
    );
    const plugin = createConnectedPlugin(client);
    const imageAnchor = { kind: "image_region", status: "attached", x: 0.1, y: 0.2, w: 0.3, h: 0.4 } as const;
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().setImageSelectionMode(true);
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: imageAnchor,
        quote: null,
        location: "image",
      });
      await plugin.savePendingNewThread("region note");
      expect(plugin.store.getState().imageSelectionMode).toBe(false);

      plugin.store.getState().setImageSelectionMode(true);
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: imageAnchor,
        quote: null,
        location: "image",
      });
      plugin.cancelPendingNewThread();
      expect(plugin.store.getState().imageSelectionMode).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("image pending: creation failure keeps the image selection toggle armed", async () => {
    const client = makeClient();
    client.createThreadSummary.mockRejectedValue(new Error("boom"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().setImageSelectionMode(true);
      plugin.store.getState().setPendingNewThread({
        filePath,
        anchor: { kind: "image_region", status: "attached", x: 0.1, y: 0.2, w: 0.3, h: 0.4 },
        quote: null,
        location: "image",
      });
      await plugin.savePendingNewThread("region note");
      expect(plugin.store.getState().imageSelectionMode).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("replyToThread always adds a draft and never dispatches", async () => {
    const client = makeClient();
    client.addComment.mockResolvedValue(summaryOf(draftThread()));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.replyToThread(filePath, "thr_a", "hello");
      expect(client.addComment).toHaveBeenCalledWith("v_test", "thr_a", {
        author_role: "user",
        body: "hello",
        pending_state: "draft",
      });
      expect(client.createBatch).not.toHaveBeenCalled();
      expect(plugin.store.getState().threadsByFile[filePath]?.[0]).toMatchObject({ id: "thr_a" });
    } finally {
      plugin.onunload();
    }
  });

  it("updateComment PUTs the body and upserts the thread from the response", async () => {
    const client = makeClient();
    client.updateComment.mockResolvedValue(
      summaryOf(draftThread({ messages: [draftMessage("edited")] })),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.updateComment(filePath, "thr_a", "cmt_1", "edited");
      expect(client.updateComment).toHaveBeenCalledWith("v_test", "thr_a", "cmt_1", "edited");
      const stored = plugin.store.getState().threadsByFile[filePath]?.[0];
      expect(stored?.messages[0]?.body).toBe("edited");
    } finally {
      plugin.onunload();
    }
  });

  it("updateComment reconciles from the daemon on a 409 instead of notifying", async () => {
    const client = makeClient();
    client.updateComment.mockRejectedValue(
      new Error("Parley daemon PUT /v1/vaults/v_test/threads/thr_a/comments/cmt_1 failed (409): not a draft"),
    );
    client.getFileThreadsDocument.mockResolvedValue(fileDoc([draftThread({ pending_state: "pending_agent" })]));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.updateComment(filePath, "thr_a", "cmt_1", "edited");
      expect(client.getFileThreadsDocument).toHaveBeenCalledWith("v_test", filePath);
      expect(plugin.store.getState().threadsByFile[filePath]?.[0]?.pending_state).toBe("pending_agent");
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Save failed"))).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("deleteComment removes the thread when the daemon deleted it with its last message", async () => {
    const client = makeClient();
    client.getFileThreadsDocument.mockResolvedValue(fileDoc([]));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, draftThread());
      await plugin.deleteComment(filePath, "thr_a", "cmt_1");
      expect(client.deleteComment).toHaveBeenCalledWith("v_test", "thr_a", "cmt_1");
      expect(plugin.store.getState().threadsByFile[filePath]).toEqual([]);
      expect(plugin.store.getState().vaultThreadSummaries).toEqual([]);
    } finally {
      plugin.onunload();
    }
  });

  it("deleteComment keeps the thread when the daemon still returns it", async () => {
    const client = makeClient();
    client.getFileThreadsDocument.mockResolvedValue(fileDoc([draftThread({ messages: [] })]));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, draftThread());
      await plugin.deleteComment(filePath, "thr_a", "cmt_1");
      expect(plugin.store.getState().threadsByFile[filePath]?.[0]).toMatchObject({ id: "thr_a", messages: [] });
    } finally {
      plugin.onunload();
    }
  });

  it("sendThreadBatch reuses a running session through the shared batch path", async () => {
    const client = makeClient();
    client.createPtySession.mockResolvedValue(session("one"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.spawnSession();
      plugin.store.getState().toggleDraftStaged("thr_a", false);
      await plugin.sendThreadBatch("thr_a");
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "one", true);
      expect(plugin.store.getState().excludedDraftIds).toEqual({});
    } finally {
      plugin.onunload();
    }
  });

  it("sendThreadBatch spawns the default preset when no session is running", async () => {
    const client = makeClient();
    client.createPtySession.mockResolvedValue(session("fresh"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.sendThreadBatch("thr_a");
      expect(client.createPtySession).toHaveBeenCalledTimes(1);
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "fresh", true);
    } finally {
      plugin.onunload();
    }
  });

  it("sendThreadBatch surfaces a Notice when the batch dispatch fails", async () => {
    const client = makeClient();
    client.createPtySession.mockResolvedValue(session("one"));
    client.createBatch.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/batches failed (409): pty_session_not_running"),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.spawnSession();
      // The controller must swallow the rejection (Notice above) instead of
      // letting it escape as an unhandled rejection from the Send button.
      await expect(plugin.sendThreadBatch("thr_a")).resolves.toBeUndefined();
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(
        messages.some((m) => m.includes("Send failed") && m.includes("pty_session_not_running")),
      ).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("unsendThread POSTs the unsend route and stays silent on success", async () => {
    const client = makeClient();
    client.unsendThread.mockResolvedValue(summaryOf(draftThread()));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.unsendThread("thr_a");
      expect(client.unsendThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(mockNotices.instances).toHaveLength(0);
    } finally {
      plugin.onunload();
    }
  });

  it("unsendThread surfaces a Notice when the daemon rejects with a non-409 failure", async () => {
    // BUG-15 moved the 409 not_pending case to a silent getThread refresh
    // (covered in slice6Plugin.test.ts); a genuine failure still Notices.
    const client = makeClient();
    client.unsendThread.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/threads/thr_a/unsend failed (500): internal"),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.unsendThread("thr_a");
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Unsend failed") && m.includes("internal"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread unsends then re-dispatches to the batch's live session", async () => {
    const client = makeClient();
    client.createPtySession.mockResolvedValue(session("one"));
    client.unsendThread.mockResolvedValue(summaryOf(draftThread()));
    client.getBatch.mockResolvedValue(batchManifest({ target_pty_session_id: "one" }));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      await plugin.spawnSession();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.unsendThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(client.getBatch).toHaveBeenCalledWith("v_test", "batch_1");
      // Resend re-dispatches to the original target with auto-submit on.
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "one", true);
      expect(mockNotices.instances.some((n) => String(n.message).includes("No live terminal"))).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread spawns a fresh terminal when the batch's terminal is gone", async () => {
    const client = makeClient();
    client.unsendThread.mockResolvedValue(summaryOf(draftThread()));
    client.getBatch.mockResolvedValue(batchManifest({ target_pty_session_id: "dead" }));
    client.createPtySession.mockResolvedValue(session("fresh"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.unsendThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(client.getBatch).toHaveBeenCalledWith("v_test", "batch_1");
      // Dead target: spawn a fresh terminal from the default preset and resend there.
      expect(client.createPtySession).toHaveBeenCalledTimes(1);
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "fresh", true);
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Original terminal is gone"))).toBe(true);
      expect(messages.some((m) => m.includes("No live terminal"))).toBe(false);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread falls back to a fresh terminal when the batch record is unreachable", async () => {
    const client = makeClient();
    client.unsendThread.mockResolvedValue(summaryOf(draftThread()));
    client.getBatch.mockRejectedValue(
      new Error("Parley daemon GET /v1/vaults/v_test/batches/batch_1 failed (404): batch_not_found"),
    );
    client.createPtySession.mockResolvedValue(session("fresh"));
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.unsendThread).toHaveBeenCalledWith("v_test", "thr_a");
      expect(client.getBatch).toHaveBeenCalledWith("v_test", "batch_1");
      expect(client.createPtySession).toHaveBeenCalledTimes(1);
      expect(client.createBatch).toHaveBeenCalledWith("v_test", ["thr_a"], "fresh", true);
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("batch record was unreachable"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread bails when the unsend fails", async () => {
    const client = makeClient();
    client.unsendThread.mockRejectedValue(
      new Error("Parley daemon POST /v1/vaults/v_test/threads/thr_a/unsend failed (500): internal"),
    );
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, pendingThread());

      await plugin.resendThread("thr_a");

      expect(client.getBatch).not.toHaveBeenCalled();
      expect(client.createPtySession).not.toHaveBeenCalled();
      expect(client.createBatch).not.toHaveBeenCalled();
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Unsend failed"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("resendThread guards non-pending threads without calling the daemon", async () => {
    const client = makeClient();
    const plugin = createConnectedPlugin(client);
    try {
      await plugin.reconnectDaemonAndSync();
      plugin.store.getState().upsertThread(filePath, draftThread());

      await plugin.resendThread("thr_a");

      expect(client.unsendThread).not.toHaveBeenCalled();
      expect(client.getBatch).not.toHaveBeenCalled();
      expect(client.createBatch).not.toHaveBeenCalled();
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("Only pending threads"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });
});

describe("jumpToThread anchor navigation", () => {
  const filePath = "notes/a.md";

  function threadWithAnchor(anchor: CommentThread["anchor"]): CommentThread {
    return {
      id: "thr_a",
      status: "open",
      pending_state: "idle",
      active_batch_id: null,
      unread: false,
      created_at: "2026-01-01T00:00:00Z",
      updated_at: "2026-01-01T00:00:00Z",
      resolved_at: null,
      anchor,
      messages: [],
      suggestion: null,
      tags: [],
    };
  }

  function textAnchor(startLine: number, endLine: number): CommentThread["anchor"] {
    return {
      kind: "markdown_text",
      status: "attached",
      exact: "x",
      current_text: "x",
      prefix: "",
      suffix: "",
      start_line: startLine,
      end_line: endLine,
      start_offset: 0,
      end_offset: 1,
    };
  }

  interface EditorMock {
    setCursor: (...args: unknown[]) => void;
    scrollIntoView: (...args: unknown[]) => void;
    focus: (...args: unknown[]) => void;
  }

  function makePlugin(
    editor: EditorMock,
    file: TFile | null,
    openFile: (...args: unknown[]) => Promise<unknown>,
    leaves: readonly unknown[] = [],
    setActiveLeaf: (...args: unknown[]) => Promise<unknown> = async () => {},
    vaultPath: string = filePath,
  ) {
    const app = {
      vault: { getAbstractFileByPath: (p: string) => (p === vaultPath ? file : null) },
      workspace: {
        getLeaf: () => ({ openFile }),
        getLeavesOfType: () => leaves,
        iterateAllLeaves: (callback: (leaf: unknown) => void) => {
          for (const leaf of leaves) {
            callback(leaf);
          }
        },
        setActiveLeaf,
        getActiveViewOfType: () => ({ editor }),
      },
    } as unknown as App;
    return new ParleyPlugin(app, {} as PluginManifest);
  }

  function makeEditor() {
    return { setCursor: vi.fn(), scrollIntoView: vi.fn(), focus: vi.fn() };
  }

  beforeEach(() => {
    mockNotices.instances.length = 0;
  });

  it("opens the file, selects the thread, and scrolls the anchored range into view", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const plugin = makePlugin(editor, new TFile(filePath), openFile);
    try {
      await plugin.jumpToThread(filePath, threadWithAnchor(textAnchor(5, 7)));
      expect(openFile).toHaveBeenCalledTimes(1);
      expect(plugin.store.getState().selectedThreadId).toBe("thr_a");
      expect(editor.setCursor).toHaveBeenCalledWith({ line: 4, ch: 0 });
      expect(editor.scrollIntoView).toHaveBeenCalledWith(
        { from: { line: 4, ch: 0 }, to: { line: 6, ch: 0 } },
        true,
      );
      expect(editor.focus).toHaveBeenCalledTimes(1);
    } finally {
      plugin.onunload();
    }
  });

  it("opens the file without scrolling for anchors without line coordinates", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const plugin = makePlugin(editor, new TFile(filePath), openFile);
    try {
      await plugin.jumpToThread(filePath, threadWithAnchor({ kind: "file", status: "attached" }));
      expect(openFile).toHaveBeenCalledTimes(1);
      expect(plugin.store.getState().selectedThreadId).toBe("thr_a");
      expect(editor.setCursor).not.toHaveBeenCalled();
      expect(editor.scrollIntoView).not.toHaveBeenCalled();
    } finally {
      plugin.onunload();
    }
  });

  it("switches to the existing tab instead of replacing the current one", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const setActiveLeaf = vi.fn().mockResolvedValue(undefined);
    const view = Object.assign(new MarkdownView({} as never), {
      file: new TFile(filePath),
    });
    const plugin = makePlugin(
      editor,
      new TFile(filePath),
      openFile,
      [{ view }],
      setActiveLeaf,
    );
    try {
      await plugin.jumpToThread(filePath, threadWithAnchor(textAnchor(5, 7)));
      expect(setActiveLeaf).toHaveBeenCalledTimes(1);
      expect(openFile).not.toHaveBeenCalled();
      expect(editor.setCursor).toHaveBeenCalledWith({ line: 4, ch: 0 });
    } finally {
      plugin.onunload();
    }
  });

  it("notices and does not open when the anchored file is missing", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const plugin = makePlugin(editor, null, openFile);
    try {
      await plugin.jumpToThread(filePath, threadWithAnchor(textAnchor(1, 1)));
      expect(openFile).not.toHaveBeenCalled();
      const messages = mockNotices.instances.map((n) => String(n.message));
      expect(messages.some((m) => m.includes("File not found"))).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("reuses the open image leaf for image_region threads instead of opening a tab", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const setActiveLeaf = vi.fn().mockResolvedValue(undefined);
    const imageLeaf = { view: { file: { path: "img/a.png" } } };
    const plugin = makePlugin(
      editor,
      new TFile("img/a.png"),
      openFile,
      [imageLeaf],
      setActiveLeaf,
      "img/a.png",
    );
    try {
      await plugin.jumpToThread(
        "img/a.png",
        threadWithAnchor({
          kind: "image_region",
          status: "attached",
          x: 0.1,
          y: 0.2,
          w: 0.3,
          h: 0.4,
        }),
      );
      expect(setActiveLeaf).toHaveBeenCalledWith(imageLeaf, { focus: true });
      expect(openFile).not.toHaveBeenCalled();
      expect(editor.setCursor).not.toHaveBeenCalled();
      expect(plugin.store.getState().selectedThreadId).toBe("thr_a");
    } finally {
      plugin.onunload();
    }
  });

  it("reuses a deferred background markdown leaf and awaits loadIfDeferred instead of opening a duplicate tab", async () => {
    const editor = makeEditor();
    const openFile = vi.fn().mockResolvedValue(undefined);
    const setActiveLeaf = vi.fn().mockResolvedValue(undefined);
    const deferredLeaf: {
      view: unknown;
      isDeferred: boolean;
      getViewState: () => { type: string; state: { file: string } };
      loadIfDeferred: ReturnType<typeof vi.fn>;
    } = {
      view: {}, // DeferredView has no `file` and is not a MarkdownView
      isDeferred: true,
      getViewState: () => ({ type: "markdown", state: { file: filePath } }),
      loadIfDeferred: vi.fn(async () => {
        deferredLeaf.isDeferred = false;
        deferredLeaf.view = Object.assign(new MarkdownView({} as never), {
          file: new TFile(filePath),
          editor,
        });
      }),
    };
    const plugin = makePlugin(
      makeEditor(),
      new TFile(filePath),
      openFile,
      [deferredLeaf],
      setActiveLeaf,
    );
    try {
      await plugin.jumpToThread(filePath, threadWithAnchor(textAnchor(5, 7)));
      expect(setActiveLeaf).toHaveBeenCalledWith(deferredLeaf, { focus: true });
      expect(deferredLeaf.loadIfDeferred).toHaveBeenCalledTimes(1);
      expect(openFile).not.toHaveBeenCalled();
      expect(editor.setCursor).toHaveBeenCalledWith({ line: 4, ch: 0 });
      expect(editor.scrollIntoView).toHaveBeenCalledWith(
        { from: { line: 4, ch: 0 }, to: { line: 6, ch: 0 } },
        true,
      );
      expect(editor.focus).toHaveBeenCalledTimes(1);
    } finally {
      plugin.onunload();
    }
  });
});
