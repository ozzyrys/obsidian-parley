import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
import { setTimeout as delay } from "node:timers/promises";
import os from "node:os";
import path from "node:path";
import {
  type CommentThread,
  type CreateThreadPayload,
  type HealthResponseDto,
  type RegisterVaultResponseDto,
  type ReviewBatchManifestDto,
  type RuntimeLockInfo,
} from "../protocol";

export function resolveAppDataRoot(overrideDir?: string): string {
  if (overrideDir && overrideDir.trim().length > 0) {
    return overrideDir;
  }
  const envOverride = process.env["PARLEY_APPDATA_DIR"];
  if (envOverride && envOverride.trim().length > 0) {
    return envOverride;
  }
  if (process.platform === "win32") {
    const localAppData =
      process.env["LOCALAPPDATA"] ?? path.join(os.homedir(), "AppData", "Local");
    return path.join(localAppData, "Parley");
  }
  if (process.platform === "darwin") {
    return path.join(os.homedir(), "Library", "Application Support", "Parley");
  }
  const xdgData =
    process.env["XDG_DATA_HOME"] ??
    path.join(os.homedir(), ".local", "share");
  return path.join(xdgData, "parley");
}

export async function readRuntimeLock(appDataRoot?: string): Promise<RuntimeLockInfo | null> {
  const lockPath = path.join(resolveAppDataRoot(appDataRoot), "runtime.json");
  try {
    const raw = await readFile(lockPath, "utf-8");
    return JSON.parse(raw) as RuntimeLockInfo;
  } catch {
    return null;
  }
}

export class ParleyDaemonClient {
  private readonly baseUrl: string;
  private readonly token: string;

  constructor(lockInfo: RuntimeLockInfo) {
    this.baseUrl = `http://${lockInfo.host}:${lockInfo.port}`;
    this.token = lockInfo.token;
  }

  static async ensureRunning(options: {
    readonly binaryPath: string;
    readonly appDataRoot?: string;
    readonly startupTimeoutMs?: number;
  }): Promise<ParleyDaemonClient> {
    const existing = await readRuntimeLock(options.appDataRoot);
    if (existing) {
      const client = new ParleyDaemonClient(existing);
      if (await client.isHealthy()) {
        return client;
      }
    }

    const args = ["serve"];
    if (options.appDataRoot) {
      args.push("--app-data", options.appDataRoot);
    }

    const child = spawn(options.binaryPath, args, {
      detached: true,
      stdio: "ignore",
      windowsHide: true,
    });
    child.unref();

    const deadline = Date.now() + (options.startupTimeoutMs ?? 3000);
    while (Date.now() < deadline) {
      await delay(50);
      const lock = await readRuntimeLock(options.appDataRoot);
      if (lock) {
        const client = new ParleyDaemonClient(lock);
        if (await client.isHealthy()) {
          return client;
        }
      }
    }

    throw new Error("Timed out waiting for parley daemon runtime.json readiness.");
  }

  async isHealthy(): Promise<boolean> {
    try {
      const health = await this.requestJson<HealthResponseDto>("GET", "/v1/health");
      return health.protocol_version === 1;
    } catch {
      return false;
    }
  }

  async registerVault(vaultPath: string, obsidianAppId?: string): Promise<RegisterVaultResponseDto> {
    return this.requestJson<RegisterVaultResponseDto>("POST", "/v1/vaults/register", {
      vault_path: vaultPath,
      obsidian_app_id: obsidianAppId ?? null,
    });
  }

  async getFileThreads(vaultId: string, relativePath: string): Promise<readonly CommentThread[]> {
    const encoded = relativePath.split("/").map(encodeURIComponent).join("/");
    const doc = await this.requestJson<{ readonly threads: readonly CommentThread[] }>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/files/${encoded}`,
    );
    return doc.threads;
  }

  async createThread(vaultId: string, payload: CreateThreadPayload): Promise<CommentThread> {
    const summary = await this.requestJson<{ readonly thread: CommentThread }>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads`,
      payload,
    );
    return summary.thread;
  }

  async createBatch(
    vaultId: string,
    threadIds: readonly string[],
    targetPtySessionId?: string,
  ): Promise<ReviewBatchManifestDto> {
    return this.requestJson<ReviewBatchManifestDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/batches`,
      {
        thread_ids: threadIds,
        target_pty_session_id: targetPtySessionId ?? null,
        auto_submit: true,
      },
    );
  }

  private async requestJson<T>(method: string, route: string, body?: unknown): Promise<T> {
    const headers: Record<string, string> = {
      Authorization: `Bearer ${this.token}`,
    };
    let serializedBody: string | undefined;
    if (body !== undefined) {
      headers["Content-Type"] = "application/json";
      serializedBody = JSON.stringify(body);
    }

    const resp = await fetch(`${this.baseUrl}${route}`, {
      method,
      headers,
      body: serializedBody,
    });

    if (!resp.ok) {
      const errText = await resp.text();
      throw new Error(`Parley daemon ${method} ${route} failed (${resp.status}): ${errText}`);
    }

    return (await resp.json()) as T;
  }
}
