import { beforeEach, describe, expect, it, vi } from "vitest";
import type { RuntimeLockInfo } from "../src/protocol";
import { ParleyDaemonClient } from "../src/daemon/client";

const { requestUrlMock } = vi.hoisted(() => ({ requestUrlMock: vi.fn() }));

// The vitest alias swaps `obsidian` for tests/obsidianMock.ts; extend it with
// requestUrl. The json getter mirrors Obsidian's RequestUrlResponse: JSON.parse
// of the raw text, so an empty body throws "Unexpected end of JSON input".
vi.mock("obsidian", async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>();
  return { ...actual, requestUrl: requestUrlMock };
});
function response(status: number, text: string) {
  return {
    status,
    text,
    get json(): unknown {
      return JSON.parse(this.text);
    },
  };
}

const lock: RuntimeLockInfo = {
  protocol_version: 1,
  binary_version: "0.1.0",
  pid: 1,
  host: "127.0.0.1",
  port: 9,
  token: "tok",
  started_at_utc: "2026-01-01T00:00:00Z",
};

describe("ParleyDaemonClient HTTP semantics", () => {
  beforeEach(() => {
    requestUrlMock.mockReset();
  });

  it("deleteComment resolves on 204 No Content without parsing an empty body", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(response(204, ""));

    await expect(client.deleteComment("v_test", "thr_a", "cmt_1")).resolves.toBeUndefined();
    expect(requestUrlMock).toHaveBeenCalledWith(
      expect.objectContaining({
        method: "DELETE",
        url: "http://127.0.0.1:9/v1/vaults/v_test/threads/thr_a/comments/cmt_1",
      }),
    );
  });

  it("deleteThread parses the JSON ok-status body", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(response(200, '{"ok":true}'));

    await expect(client.deleteThread("v_test", "thr_a")).resolves.toEqual({ ok: true });
  });

  it("still surfaces non-2xx responses with status and body", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(response(404, '{"error":"thread_not_found"}'));

    await expect(client.deleteThread("v_test", "thr_a")).rejects.toThrow(/failed \(404\)/);
  });

  it("unsendThread POSTs to the thread's unsend route and parses the summary", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(
      response(
        200,
        JSON.stringify({
          file_path: "notes/a.md",
          thread: {
            id: "thr_a",
            status: "open",
            pending_state: "draft",
            active_batch_id: null,
            unread: false,
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-02T00:00:00Z",
            resolved_at: null,
            anchor: { kind: "file", status: "attached" },
            messages: [],
            suggestion: null,
          },
          surrounding_context: null,
          context_start_line: null,
          context_end_line: null,
        }),
      ),
    );

    const summary = await client.unsendThread("v_test", "thr_a");

    expect(requestUrlMock).toHaveBeenCalledWith(
      expect.objectContaining({
        method: "POST",
        url: "http://127.0.0.1:9/v1/vaults/v_test/threads/thr_a/unsend",
      }),
    );
    expect(summary.thread.id).toBe("thr_a");
    expect(summary.thread.pending_state).toBe("draft");
    expect(summary.thread.active_batch_id).toBeNull();
  });

  it("unsendThread surfaces a 409 not_pending rejection", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(response(409, '{"error":"not_pending"}'));

    await expect(client.unsendThread("v_test", "thr_a")).rejects.toThrow(/failed \(409\)/);
  });

  it("getBatch GETs the batch manifest and parses target session + items", async () => {
    const client = new ParleyDaemonClient(lock);
    requestUrlMock.mockResolvedValue(
      response(
        200,
        JSON.stringify({
          batch_id: "batch_1",
          vault_id: "v_test",
          vault_root: "C:/vault",
          target_pty_session_id: "sess_1",
          handoff_prompt: "go",
          created_at_utc: "2026-01-01T00:00:00Z",
          items: [{ thread_id: "thr_a", file_path: "notes/a.md" }],
        }),
      ),
    );

    const manifest = await client.getBatch("v_test", "batch_1");

    expect(requestUrlMock).toHaveBeenCalledWith(
      expect.objectContaining({
        method: "GET",
        url: "http://127.0.0.1:9/v1/vaults/v_test/batches/batch_1",
      }),
    );
    expect(manifest.batch_id).toBe("batch_1");
    expect(manifest.target_pty_session_id).toBe("sess_1");
    expect(manifest.items).toHaveLength(1);
  });
});