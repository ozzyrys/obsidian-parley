import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { setTimeout as delay } from "node:timers/promises";
import os from "node:os";
import path from "node:path";
import { requestUrl } from "obsidian";
import {
  type AddCommentRequestDto,
  type CreatePtySessionRequestDto,
  type CreateThreadPayload,
  type FileThreadsDocumentDto,
  type HealthResponseDto,
  type OkStatusResponseDto,
  type PtySessionInfoDto,
  type ReanchorThreadRequestDto,
  type ReconcileBufferRequestDto,
  type RegisterVaultResponseDto,
  type ResolveThreadRequestDto,
  type ReviewBatchManifestDto,
  type RuntimeLockInfo,
  type SkillInstallStatusDto,
  type SuggestionDecisionRequestDto,
  type ThreadSummaryDto,
  type SetThreadTagsRequestDto,
} from "../protocol";
import type { DaemonLifecycle } from "../settingsModel";

const DAEMON_REQUEST_TIMEOUT_MS = 10_000;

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

/**
 * Vault-scoped daemon state root: <vault>/.parley/daemon — next to the vault's
 * other Parley data (.parley/threads), mirroring the plugin-folder convention
 * so daemon state stays inside the vault by default.
 */
export function resolveVaultAppDataRoot(vaultBasePath: string): string {
  return path.join(vaultBasePath, ".parley", "daemon");
}

/**
 * SEC-3: validate the machine-written `runtime.json` payload before trusting it.
 * Any violation ⇒ treat the lock as absent so callers spawn a fresh daemon
 * instead of connecting to a potentially hostile host.
 */
export function parseRuntimeLock(value: unknown): RuntimeLockInfo | null {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return null;
  }
  const candidate = value as Record<string, unknown>;
  if (candidate["protocol_version"] !== 1) {
    return null;
  }
  const host = candidate["host"];
  if (host !== "127.0.0.1" && host !== "localhost") {
    return null;
  }
  const port = candidate["port"];
  if (typeof port !== "number" || !Number.isInteger(port) || port < 1 || port > 65535) {
    return null;
  }
  const token = candidate["token"];
  if (typeof token !== "string" || token.trim().length === 0) {
    return null;
  }
  return value as RuntimeLockInfo;
}

export async function readRuntimeLock(appDataRoot?: string): Promise<RuntimeLockInfo | null> {
  const lockPath = path.join(resolveAppDataRoot(appDataRoot), "runtime.json");
  try {
    const raw = await readFile(lockPath, "utf-8");
    return parseRuntimeLock(JSON.parse(raw));
  } catch {
    return null;
  }
}

export class ParleyDaemonClient {
  private readonly wsBaseUrl: string;
  private readonly baseUrl: string;
  private readonly token: string;
  private readonly lockInfo: RuntimeLockInfo;

  constructor(lockInfo: RuntimeLockInfo) {
    this.lockInfo = lockInfo;
    this.baseUrl = `http://${lockInfo.host}:${lockInfo.port}`;
    this.wsBaseUrl = `ws://${lockInfo.host}:${lockInfo.port}`;
    this.token = lockInfo.token;
  }

  get runtimeInfo(): RuntimeLockInfo {
    return this.lockInfo;
  }

  get wsProtocols(): string[] {
    return ["parley.v1", `bearer.${this.token}`];
  }

  buildEventsWsUrl(vaultId: string, sinceSeq?: number | null, lifecycle?: DaemonLifecycle): string {
    const params = new URLSearchParams({ vault_id: vaultId });
    if (sinceSeq !== undefined && sinceSeq !== null && sinceSeq >= 0) {
      params.set("since_seq", String(sinceSeq));
    }
    // `client=ui` marks this socket as the Obsidian UI client (the daemon tracks UI
    // presence for lifecycle decisions); `lifecycle` live-updates the daemon's mode.
    params.set("client", "ui");
    if (lifecycle !== undefined) {
      params.set("lifecycle", lifecycle);
    }
    return `${this.wsBaseUrl}/v1/events?${params.toString()}`;
  }

  buildPtyStreamWsUrl(sessionId: string, replay: boolean): string {
    const params = new URLSearchParams({ replay: replay ? "true" : "false" });
    return `${this.wsBaseUrl}/v1/pty/${encodeURIComponent(sessionId)}/stream?${params.toString()}`;
  }

  static async ensureRunning(options: {
    readonly binaryPath: string;
    readonly appDataRoot?: string;
    readonly startupTimeoutMs?: number;
    readonly lifecycle: DaemonLifecycle;
  }): Promise<ParleyDaemonClient> {
    const existing = await readRuntimeLock(options.appDataRoot);
    if (existing) {
      const client = new ParleyDaemonClient(existing);
      if (await client.isHealthy()) {
        return client;
      }
    }

    if (!existsSync(options.binaryPath)) {
      const installCmd =
        process.platform === "win32"
          ? "irm https://github.com/ozzyrys/obsidian-parley/releases/latest/download/install.ps1 | iex"
          : "curl -fsSL https://github.com/ozzyrys/obsidian-parley/releases/latest/download/install.sh | sh";
      throw new Error(
        `Parley daemon binary not found at '${options.binaryPath}' or on PATH. Run from your vault folder: ${installCmd} — or configure "Daemon binary path" in Parley settings.`,
      );
    }

    const args = ["serve", "--lifecycle", options.lifecycle];
    if (options.appDataRoot) {
      args.push("--app-data", options.appDataRoot);
    }

    let spawnFailureMessage: string | null = null;
    const child = spawn(options.binaryPath, args, {
      detached: true,
      stdio: "ignore",
      windowsHide: true,
    });
    child.on("error", (err) => {
      spawnFailureMessage = err.message;
    });
    child.unref();

    const deadline = Date.now() + (options.startupTimeoutMs ?? 3000);
    while (Date.now() < deadline) {
      if (spawnFailureMessage !== null) {
        throw new Error(
          `Failed to spawn parley daemon ('${options.binaryPath}'): ${spawnFailureMessage}`,
        );
      }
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
      storage_mode: "vault_hidden_folder",
    });
  }

  async listThreads(
    vaultId: string,
    opts?: {
      readonly file?: string;
      readonly status?: "open" | "resolved" | "pending_agent" | "all";
      readonly pending?: boolean;
    },
  ): Promise<readonly ThreadSummaryDto[]> {
    const params = new URLSearchParams();
    if (opts?.file) {
      params.set("file", opts.file);
    }
    if (opts?.status) {
      params.set("status", opts.status);
    }
    if (opts?.pending !== undefined) {
      params.set("pending", opts.pending ? "true" : "false");
    }
    const query = params.toString();
    return this.requestJson<readonly ThreadSummaryDto[]>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads${query.length > 0 ? `?${query}` : ""}`,
    );
  }

  async getThread(
    vaultId: string,
    threadId: string,
    contextLines?: number,
  ): Promise<ThreadSummaryDto> {
    const query =
      contextLines !== undefined
        ? `?context_lines=${encodeURIComponent(String(contextLines))}`
        : "";
    return this.requestJson<ThreadSummaryDto>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}${query}`,
    );
  }

  async getFileThreadsDocument(
    vaultId: string,
    relativePath: string,
  ): Promise<FileThreadsDocumentDto> {
    const encoded = relativePath.split("/").map(encodeURIComponent).join("/");
    return this.requestJson<FileThreadsDocumentDto>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/files/${encoded}`,
    );
  }

  async createThreadSummary(
    vaultId: string,
    payload: CreateThreadPayload,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads`,
      payload,
    );
  }

  async setThreadTags(
    vaultId: string,
    threadId: string,
    tags: readonly string[],
  ): Promise<ThreadSummaryDto> {
    const body: SetThreadTagsRequestDto = { tags };
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/tags`,
      body,
    );
  }

  async addComment(
    vaultId: string,
    threadId: string,
    payload: AddCommentRequestDto,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/comments`,
      payload,
    );
  }

  async updateComment(
    vaultId: string,
    threadId: string,
    commentId: string,
    body: string,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "PUT",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/comments/${encodeURIComponent(commentId)}`,
      { body },
    );
  }

  async deleteComment(
    vaultId: string,
    threadId: string,
    commentId: string,
  ): Promise<void> {
    await this.requestJson<null>(
      "DELETE",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/comments/${encodeURIComponent(commentId)}`,
    );
  }

  async decideSuggestion(
    vaultId: string,
    threadId: string,
    suggestionId: string,
    payload: SuggestionDecisionRequestDto,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/suggestions/${encodeURIComponent(suggestionId)}/decision`,
      payload,
    );
  }

  async resolveThread(
    vaultId: string,
    threadId: string,
    payload: ResolveThreadRequestDto,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/resolve`,
      payload,
    );
  }

  async reanchorThread(
    vaultId: string,
    threadId: string,
    payload: ReanchorThreadRequestDto,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/reanchor`,
      payload,
    );
  }

  async reconcileBuffer(
    vaultId: string,
    payload: ReconcileBufferRequestDto,
  ): Promise<FileThreadsDocumentDto> {
    return this.requestJson<FileThreadsDocumentDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/anchors/reconcile`,
      payload,
    );
  }

  async renameVaultPath(
    vaultId: string,
    oldPath: string,
    newPath: string,
  ): Promise<OkStatusResponseDto> {
    return this.requestJson<OkStatusResponseDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/files/rename`,
      { old_path: oldPath, new_path: newPath },
    );
  }

  async deleteThread(vaultId: string, threadId: string): Promise<OkStatusResponseDto> {
    return this.requestJson<OkStatusResponseDto>(
      "DELETE",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}`,
    );
  }

  async setThreadUnread(
    vaultId: string,
    threadId: string,
    unread: boolean,
  ): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/read`,
      { unread },
    );
  }

  /** Reverts a pending_agent thread back to draft (daemon unsend). */
  async unsendThread(vaultId: string, threadId: string): Promise<ThreadSummaryDto> {
    return this.requestJson<ThreadSummaryDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/threads/${encodeURIComponent(threadId)}/unsend`,
    );
  }

  async getSkillStatus(vaultId: string): Promise<SkillInstallStatusDto> {
    return this.requestJson<SkillInstallStatusDto>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/skills/status`,
    );
  }

  async installSkills(vaultId: string): Promise<SkillInstallStatusDto> {
    return this.requestJson<SkillInstallStatusDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/skills/install`,
    );
  }

  async removeSkills(vaultId: string): Promise<SkillInstallStatusDto> {
    return this.requestJson<SkillInstallStatusDto>(
      "DELETE",
      `/v1/vaults/${encodeURIComponent(vaultId)}/skills`,
    );
  }

  async createBatch(
    vaultId: string,
    threadIds: readonly string[],
    targetPtySessionId?: string,
    autoSubmit = true,
  ): Promise<ReviewBatchManifestDto> {
    return this.requestJson<ReviewBatchManifestDto>(
      "POST",
      `/v1/vaults/${encodeURIComponent(vaultId)}/batches`,
      {
        thread_ids: threadIds,
        target_pty_session_id: targetPtySessionId ?? null,
        auto_submit: autoSubmit,
      },
    );
  }

  async getBatch(vaultId: string, batchId: string): Promise<ReviewBatchManifestDto> {
    return this.requestJson<ReviewBatchManifestDto>(
      "GET",
      `/v1/vaults/${encodeURIComponent(vaultId)}/batches/${encodeURIComponent(batchId)}`,
    );
  }

  async listPtySessions(vaultId?: string): Promise<readonly PtySessionInfoDto[]> {
    const query =
      vaultId && vaultId.trim().length > 0
        ? `?vault_id=${encodeURIComponent(vaultId)}`
        : "";
    return this.requestJson<readonly PtySessionInfoDto[]>("GET", `/v1/pty/sessions${query}`);
  }

  async createPtySession(request: CreatePtySessionRequestDto): Promise<PtySessionInfoDto> {
    return this.requestJson<PtySessionInfoDto>("POST", "/v1/pty/sessions", {
      vault_id: request.vault_id,
      working_directory: request.working_directory ?? null,
      command: request.command ?? null,
      label: request.label ?? null,
      columns: request.columns ?? 80,
      rows: request.rows ?? 24,
    });
  }

  async terminatePtySession(sessionId: string): Promise<OkStatusResponseDto> {
    return this.requestJson<OkStatusResponseDto>(
      "DELETE",
      `/v1/pty/sessions/${encodeURIComponent(sessionId)}`,
    );
  }

  async injectPtyPrompt(
    sessionId: string,
    promptText: string,
    autoSubmit = false,
  ): Promise<OkStatusResponseDto> {
    return this.requestJson<OkStatusResponseDto>(
      "POST",
      `/v1/pty/sessions/${encodeURIComponent(sessionId)}/inject`,
      {
        prompt_text: promptText,
        auto_submit: autoSubmit,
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

    // MIN-PLG-5: a live-but-hung daemon must not freeze the connect flow forever.
    // Promise.race attaches handlers to both branches, so the losing branch's
    // eventual rejection never surfaces as an unhandled rejection.
    let timeoutHandle: NodeJS.Timeout | undefined;
    try {
      const resp = await Promise.race([
        requestUrl({
          url: `${this.baseUrl}${route}`,
          method,
          headers,
          body: serializedBody,
          throw: false,
        }),
        new Promise<never>((_resolve, reject) => {
          timeoutHandle = setTimeout(() => {
            reject(
              new Error(
                `Parley daemon ${method} ${route} timed out after ${DAEMON_REQUEST_TIMEOUT_MS}ms`,
              ),
            );
          }, DAEMON_REQUEST_TIMEOUT_MS);
        }),
      ]);

      if (resp.status < 200 || resp.status >= 300) {
        throw new Error(`Parley daemon ${method} ${route} failed (${resp.status}): ${resp.text}`);
      }

      // 204 No Content (e.g. DELETE draft comment) carries an empty body;
      // JSON.parsing it would throw "Unexpected end of JSON input".
      if (resp.status === 204 || resp.text.length === 0) {
        return undefined as T;
      }

      return resp.json as T;
    } finally {
      clearTimeout(timeoutHandle);
    }
  }
}
