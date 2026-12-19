import { beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import { Notice, type App, type PluginManifest } from "obsidian";
import { ParleyDaemonClient } from "../src/daemon/client";
import type * as ClientModule from "../src/daemon/client";
import type { ParleyEventSocketOptions } from "../src/daemon/events";
import ParleyPlugin from "../src/main";
import type {
  CommentThread,
  QuestionAskedPayloadDto,
  ReviewBatchManifestDto,
  ThreadSummaryDto,
} from "../src/protocol";
import { Notice as MockNotice } from "./obsidianMock";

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

function makeThread(id = "thr_q1"): CommentThread {
  return {
    id,
    status: "open",
    pending_state: "idle",
    active_batch_id: null,
    unread: true,
    created_at: "2026-11-14T10:00:00Z",
    updated_at: "2026-11-14T10:00:00Z",
    resolved_at: null,
    anchor: {
      kind: "file",
      status: "attached",
    },
    messages: [
      {
        id: "msg_1",
        role: "agent",
        author_name: "claude",
        body: "Should this section cover Windows paths too?",
        delivery_state: "delivered",
        batch_id: null,
        created_at: "2026-11-14T10:00:00Z",
      },
    ],
    suggestion: null,
    tags: [],
  };
}

function makeSummary(filePath = "docs/spec.md", thread = makeThread()): ThreadSummaryDto {
  return {
    file_path: filePath,
    thread,
    surrounding_context: null,
    context_start_line: null,
    context_end_line: null,
    target_pty_session_id: null,
  };
}

function makeBatchManifest(threadIds: readonly string[]): ReviewBatchManifestDto {
  return {
    batch_id: "bat_headless_1",
    vault_id: "v_test",
    vault_root: "C:/vault",
    target_pty_session_id: null,
    handoff_prompt: "prompt",
    created_at_utc: "2026-11-14T10:00:00Z",
    items: threadIds.map((id) => ({
      thread_id: id,
      file_path: "docs/spec.md",
      thread: makeThread(id),
      surrounding_context: null,
      context_start_line: null,
      context_end_line: null,
      annotated_image_path: null,
      cropped_image_path: null,
    })),
  };
}

interface FakeDaemonClient {
  readonly registerVault: Mock;
  readonly listPtySessions: Mock;
  readonly createPtySession: Mock;
  readonly createBatch: Mock;
  readonly getThread: Mock;
  readonly wsProtocols: string[];
  readonly buildEventsWsUrl: Mock;
}

function makeClient(): FakeDaemonClient {
  return {
    registerVault: vi.fn().mockResolvedValue({ vault_id: "v_test" }),
    listPtySessions: vi.fn().mockResolvedValue([]),
    createPtySession: vi.fn(),
    createBatch: vi.fn().mockImplementation(async (_vaultId: string, threadIds: readonly string[]) =>
      makeBatchManifest(threadIds),
    ),
    getThread: vi.fn(),
    wsProtocols: [],
    buildEventsWsUrl: vi.fn().mockReturnValue("ws://events"),
  };
}

function createPlugin(workspaceOverrides?: Record<string, unknown>) {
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
  const daemonClient: ParleyDaemonClient = client as unknown as ParleyDaemonClient;
  vi.mocked(ParleyDaemonClient.ensureRunning).mockResolvedValue(daemonClient);
}

function waitForThreadInStore(plugin: ParleyPlugin, threadId: string): Promise<void> {
  let resolveFn!: () => void;
  const promise = new Promise<void>((resolve) => {
    resolveFn = resolve;
  });
  const unsub = plugin.store.subscribe((state) => {
    if (state.vaultThreadSummaries.some((s) => s.thread.id === threadId)) {
      unsub();
      resolveFn();
    }
  });
  return promise;
}

beforeEach(() => {
  vi.clearAllMocks();
  eventSockets.length = 0;
  MockNotice.instances.length = 0;
});

describe("Phase 5 headless batch dispatch and question toast", () => {
  it("dispatches headless batch without opening terminal or spawning a PTY session", async () => {
    const client = makeClient();
    useClient(client);
    const getLeavesOfType = vi.fn().mockReturnValue([]);
    const plugin = createPlugin({ getLeavesOfType });

    try {
      plugin.store.getState().upsertThread("docs/spec.md", {
        ...makeThread("thr_1"),
        pending_state: "draft",
      });
      plugin.store.getState().toggleDraftStaged("thr_1", false);

      await plugin.dispatchBatch(["thr_1", "thr_2"], { kind: "headless" }, true);

      expect(client.createPtySession).not.toHaveBeenCalled();
      expect(getLeavesOfType).not.toHaveBeenCalled();
      expect(client.createBatch).toHaveBeenCalledTimes(1);
      expect(client.createBatch).toHaveBeenCalledWith(
        "v_test",
        ["thr_1", "thr_2"],
        undefined,
        false,
      );
      expect(plugin.store.getState().excludedDraftIds["thr_1"]).toBeUndefined();
      expect(Notice).toBe(MockNotice);
      expect(MockNotice.instances).toHaveLength(1);
      expect(MockNotice.instances[0]?.message).toBe(
        "Review batch of 2 threads dispatched for external watcher / MCP.",
      );
    } finally {
      plugin.onunload();
    }
  });

  it("refreshes thread, shows clickable Notice, and jumps to thread on thread.question_asked", async () => {
    const client = makeClient();
    const summary = makeSummary("docs/spec.md", makeThread("thr_q1"));
    client.getThread.mockResolvedValue(summary);
    useClient(client);
    const plugin = createPlugin();
    const jumpSpy = vi.spyOn(plugin, "jumpToThread").mockResolvedValue();

    try {
      // Connect daemon and start event socket via headless batch (no PTY side effects).
      await plugin.dispatchBatch(["thr_seed"], { kind: "headless" }, false);
      MockNotice.instances.length = 0;

      const payload: QuestionAskedPayloadDto = {
        thread_id: "thr_q1",
        file_path: "docs/spec.md",
        author_name: "claude",
        preview: "Should this section cover Windows paths too?",
      };

      const updatedInStore = waitForThreadInStore(plugin, "thr_q1");

      eventSockets[0]!.options.onEvent({
        seq: 10,
        timestamp_utc: "2026-11-14T10:00:01Z",
        vault_id: "v_test",
        event: "thread.question_asked",
        file_path: "docs/spec.md",
        thread_id: "thr_q1",
        batch_id: null,
        payload,
      });

      await updatedInStore;
      // Allow the remaining synchronous steps after store upsert in handleDomainEvent to run.
      await Promise.resolve();

      expect(client.getThread).toHaveBeenCalledWith("v_test", "thr_q1");
      expect(plugin.store.getState().threadsByFile["docs/spec.md"]?.map((t) => t.id)).toContain(
        "thr_q1",
      );
      expect(MockNotice.instances).toHaveLength(1);
      const notice = MockNotice.instances[0]!;
      expect(notice.message).toBe(
        "claude asked on docs/spec.md: Should this section cover Windows paths too? (click to open)",
      );
      expect(notice.duration).toBe(12000);
      expect(notice.noticeEl.style.cursor).toBe("pointer");

      notice.noticeEl.click();
      expect(jumpSpy).toHaveBeenCalledWith("docs/spec.md", summary.thread);
      expect(notice.hidden).toBe(true);
    } finally {
      plugin.onunload();
    }
  });

  it("falls back defensively when thread.question_asked payload fields are missing", async () => {
    const client = makeClient();
    const summary = makeSummary("notes/todo.md", makeThread("thr_q2"));
    client.getThread.mockResolvedValue(summary);
    useClient(client);
    const plugin = createPlugin();

    try {
      await plugin.dispatchBatch(["thr_seed"], { kind: "headless" }, false);
      MockNotice.instances.length = 0;

      const updatedInStore = waitForThreadInStore(plugin, "thr_q2");

      eventSockets[0]!.options.onEvent({
        seq: 11,
        timestamp_utc: "2026-11-14T10:00:02Z",
        vault_id: "v_test",
        event: "thread.question_asked",
        file_path: "notes/todo.md",
        thread_id: "thr_q2",
        payload: null,
      });

      await updatedInStore;
      await Promise.resolve();

      expect(MockNotice.instances).toHaveLength(1);
      expect(MockNotice.instances[0]?.message).toBe(
        "agent asked on notes/todo.md (click to open)",
      );
    } finally {
      plugin.onunload();
    }
  });
});
