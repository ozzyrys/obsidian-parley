import { beforeEach, describe, expect, it, vi } from "vitest";
import type { App, PluginManifest } from "obsidian";
import { ParleyDaemonClient } from "../src/daemon/client";
import type { ParleyEventSocketOptions } from "../src/daemon/events";
import ParleyPlugin from "../src/main";
import type { PtySessionInfoDto } from "../src/protocol";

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
  };
}

function makeClient() {
  return {
    registerVault: vi.fn().mockResolvedValue({ vault_id: "v_test" }),
    listPtySessions: vi.fn().mockResolvedValue([]),
    createPtySession: vi.fn(),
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
});
