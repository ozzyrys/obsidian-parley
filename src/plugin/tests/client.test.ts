import { writeFileSync } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { RuntimeLockInfo } from "../src/protocol";
import { ParleyDaemonClient, parseRuntimeLock, readRuntimeLock } from "../src/daemon/client";

const { requestUrlMock } = vi.hoisted(() => ({ requestUrlMock: vi.fn() }));

// The vitest alias swaps `obsidian` for tests/obsidianMock.ts; extend it with
// requestUrl. The json getter mirrors Obsidian's RequestUrlResponse: JSON.parse
// of the raw text, so an empty body throws "Unexpected end of JSON input".
vi.mock("obsidian", async (importOriginal) => {
  const actual = await importOriginal<Record<string, unknown>>();
  return { ...actual, requestUrl: requestUrlMock };
});

const { spawnMock } = vi.hoisted(() => ({ spawnMock: vi.fn() }));
// SEC-1: the spawn pre-check tests assert spawn is never reached for a missing binary.
vi.mock("node:child_process", () => ({ spawn: spawnMock }));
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
            tags: [],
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

describe("readRuntimeLock validation (SEC-3)", () => {
  const validLock = {
    protocol_version: 1,
    binary_version: "0.1.0",
    pid: 123,
    host: "127.0.0.1",
    port: 4512,
    token: "tok",
    started_at_utc: "2026-01-01T00:00:00Z",
  };

  let dir: string;

  beforeEach(async () => {
    dir = await mkdtemp(path.join(os.tmpdir(), "parley-lock-"));
  });

  afterEach(async () => {
    await rm(dir, { recursive: true, force: true });
  });

  function writeLock(overrides: Record<string, unknown>): Promise<void> {
    return writeFile(
      path.join(dir, "runtime.json"),
      JSON.stringify({ ...validLock, ...overrides }),
      "utf-8",
    );
  }

  it("parses a valid loopback lock", async () => {
    await writeLock({});
    expect(await readRuntimeLock(dir)).toEqual(validLock);
  });

  it("accepts localhost as a loopback host", async () => {
    await writeLock({ host: "localhost" });
    expect(await readRuntimeLock(dir)).toMatchObject({ host: "localhost" });
  });

  it("rejects non-loopback hosts", async () => {
    for (const host of ["evil.example.com", "::1", "", "LOCALHOST"]) {
      await writeLock({ host });
      expect(await readRuntimeLock(dir)).toBeNull();
    }
  });

  it("rejects invalid ports", async () => {
    for (const port of [0, 65536, 9.5, "80"]) {
      await writeLock({ port });
      expect(await readRuntimeLock(dir)).toBeNull();
    }
  });

  it("rejects empty or whitespace tokens", async () => {
    for (const token of ["", "   ", "\t"]) {
      await writeLock({ token });
      expect(await readRuntimeLock(dir)).toBeNull();
    }
  });

  it("rejects protocol_version other than 1", async () => {
    for (const protocolVersion of [0, 2, "1", null]) {
      await writeLock({ protocol_version: protocolVersion });
      expect(await readRuntimeLock(dir)).toBeNull();
    }
  });

  it("rejects a lock missing protocol_version", async () => {
    const { protocol_version: _omitted, ...rest } = validLock;
    await writeFile(path.join(dir, "runtime.json"), JSON.stringify(rest), "utf-8");
    expect(await readRuntimeLock(dir)).toBeNull();
  });

  it("rejects malformed JSON and non-object payloads", async () => {
    for (const raw of ["{not json", "null", "42", '"hello"', "[1,2]"]) {
      await writeFile(path.join(dir, "runtime.json"), raw, "utf-8");
      expect(await readRuntimeLock(dir)).toBeNull();
    }
  });

  it("returns null when runtime.json is absent", async () => {
    expect(await readRuntimeLock(dir)).toBeNull();
  });

  it("parseRuntimeLock validates in memory too", () => {
    expect(parseRuntimeLock(validLock)).toEqual(validLock);
    expect(parseRuntimeLock(undefined)).toBeNull();
  });
});

describe("requestJson timeout (MIN-PLG-5)", () => {
  beforeEach(() => {
    requestUrlMock.mockReset();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("rejects with a timeout error instead of hanging on a live-but-hung daemon", async () => {
    vi.useFakeTimers();
    // A promise that never settles models a daemon whose HTTP stack is stuck.
    requestUrlMock.mockReturnValue(new Promise(() => {}));
    const client = new ParleyDaemonClient(lock);

    const pending = client.deleteThread("v_test", "thr_a");
    const assertion = expect(pending).rejects.toThrow(
      "Parley daemon DELETE /v1/vaults/v_test/threads/thr_a timed out after 10000ms",
    );

    await vi.advanceTimersByTimeAsync(10_000);
    await assertion;
  });

  it("isHealthy degrades to false on timeout", async () => {
    vi.useFakeTimers();
    requestUrlMock.mockReturnValue(new Promise(() => {}));
    const client = new ParleyDaemonClient(lock);

    const health = client.isHealthy();
    await vi.advanceTimersByTimeAsync(10_000);
    await expect(health).resolves.toBe(false);
  });
});

describe("ensureRunning binary pre-check (SEC-1)", () => {
  let dir: string;

  beforeEach(async () => {
    dir = await mkdtemp(path.join(os.tmpdir(), "parley-spawn-"));
    spawnMock.mockReset();
    requestUrlMock.mockReset();
  });

  afterEach(async () => {
    await rm(dir, { recursive: true, force: true });
  });

  it("rejects with a not-found error and never spawns when the binary is missing", async () => {
    const missing = path.join(dir, "no-such-parley.exe");

    await expect(
      ParleyDaemonClient.ensureRunning({
        binaryPath: missing,
        appDataRoot: dir,
        lifecycle: "drain",
      }),
    ).rejects.toThrow(
      `Parley daemon binary not found at '${missing}'. Configure "Daemon binary path" in Parley settings or place the binary there.`,
    );
    expect(spawnMock).not.toHaveBeenCalled();
  });

  it("returns an existing healthy daemon before checking the binary", async () => {
    await writeFile(path.join(dir, "runtime.json"), JSON.stringify(lock), "utf-8");
    requestUrlMock.mockResolvedValue(response(200, '{"protocol_version":1}'));

    const client = await ParleyDaemonClient.ensureRunning({
      binaryPath: path.join(dir, "missing.exe"),
      appDataRoot: dir,
      lifecycle: "persistent",
    });

    expect(client).toBeInstanceOf(ParleyDaemonClient);
    expect(spawnMock).not.toHaveBeenCalled();
  });
});

describe("buildEventsWsUrl (daemon lifecycle wire contract)", () => {
  it("marks the socket as the UI client and carries the lifecycle mode", () => {
    const client = new ParleyDaemonClient(lock);

    const url = new URL(client.buildEventsWsUrl("v_test", null, "drain"));

    expect(url.pathname).toBe("/v1/events");
    expect(url.searchParams.get("vault_id")).toBe("v_test");
    expect(url.searchParams.get("client")).toBe("ui");
    expect(url.searchParams.get("lifecycle")).toBe("drain");
    expect(url.searchParams.get("since_seq")).toBeNull();
  });

  it("includes since_seq when resuming and omits lifecycle when unset", () => {
    const client = new ParleyDaemonClient(lock);

    const url = new URL(client.buildEventsWsUrl("v_test", 42));

    expect(url.searchParams.get("since_seq")).toBe("42");
    expect(url.searchParams.get("client")).toBe("ui");
    expect(url.searchParams.get("lifecycle")).toBeNull();
  });
});

describe("ensureRunning spawn args (daemon lifecycle)", () => {
  let dir: string;

  beforeEach(async () => {
    dir = await mkdtemp(path.join(os.tmpdir(), "parley-spawn-"));
    spawnMock.mockReset();
    requestUrlMock.mockReset();
  });

  afterEach(async () => {
    await rm(dir, { recursive: true, force: true });
  });

  it("spawns serve with --lifecycle and --app-data when no daemon is running", async () => {
    const binary = path.join(dir, "parley.exe");
    await writeFile(binary, "", "utf-8");
    const child = { on: vi.fn(), unref: vi.fn() };
    spawnMock.mockImplementation(() => {
      // The daemon "writes" its runtime lock as soon as it starts.
      writeFileSync(path.join(dir, "runtime.json"), JSON.stringify(lock), "utf-8");
      return child;
    });
    requestUrlMock.mockResolvedValue(response(200, '{"protocol_version":1}'));

    const client = await ParleyDaemonClient.ensureRunning({
      binaryPath: binary,
      appDataRoot: dir,
      lifecycle: "drain",
    });

    expect(client).toBeInstanceOf(ParleyDaemonClient);
    expect(spawnMock).toHaveBeenCalledWith(
      binary,
      ["serve", "--lifecycle", "drain", "--app-data", dir],
      expect.anything(),
    );
  });
});

describe("setThreadTags", () => {
  it("POSTs replace-set body to tags endpoint", async () => {
    const client = new ParleyDaemonClient(lock);
    const summary = { file_path: "notes/a.md", thread: { id: "thr_a", tags: ["bug"] }, surrounding_context: null, context_start_line: null, context_end_line: null, target_pty_session_id: null };
    requestUrlMock.mockResolvedValue(response(200, JSON.stringify(summary)));
    await expect(client.setThreadTags("v_test", "thr_a", ["Bug", "docs"])).resolves.toEqual(summary);
    expect(requestUrlMock).toHaveBeenCalledWith(expect.objectContaining({
      method: "POST",
      url: "http://127.0.0.1:9/v1/vaults/v_test/threads/thr_a/tags",
      body: JSON.stringify({ tags: ["Bug", "docs"] }),
    }));
  });
});
