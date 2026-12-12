import fs from "node:fs";
import path from "node:path";

export interface AgentDetectionResult {
  readonly detected: boolean;
  readonly resolvedPath: string | null;
}

export interface AgentDetectionDeps {
  readonly env?: Readonly<Record<string, string | undefined>>;
  readonly platform?: NodeJS.Platform;
  readonly isExecutableFile?: (filePath: string) => boolean;
}

export function extractCommandExecutable(command: string | null): string | null {
  if (command === null) {
    return null;
  }

  const trimmed = command.trim();
  if (trimmed.length === 0) {
    return null;
  }

  const first = trimmed[0];
  if (first === '"' || first === "'") {
    const closeIdx = trimmed.indexOf(first, 1);
    if (closeIdx > 1) {
      return trimmed.slice(1, closeIdx);
    }
    const remainder = trimmed.slice(1).trim();
    return remainder.length > 0 ? remainder : null;
  }

  const wsMatch = /\s/.exec(trimmed);
  return wsMatch ? trimmed.slice(0, wsMatch.index) : trimmed;
}

function defaultIsExecutableFile(filePath: string, platform: NodeJS.Platform): boolean {
  try {
    if (!fs.statSync(filePath).isFile()) {
      return false;
    }
    if (platform !== "win32") {
      fs.accessSync(filePath, fs.constants.X_OK);
    }
    return true;
  } catch {
    return false;
  }
}

function getEnvCaseInsensitive(
  env: Readonly<Record<string, string | undefined>>,
  key: string,
  platform: NodeJS.Platform,
): string | undefined {
  if (platform !== "win32") {
    return env[key];
  }
  const lower = key.toLowerCase();
  for (const [k, v] of Object.entries(env)) {
    if (k.toLowerCase() === lower) {
      return v;
    }
  }
  return undefined;
}

function getWindowsPathExts(env: Readonly<Record<string, string | undefined>>): readonly string[] {
  const raw = getEnvCaseInsensitive(env, "PATHEXT", "win32") ?? ".COM;.EXE;.BAT;.CMD";
  const exts = raw
    .split(";")
    .map((ext) => ext.trim())
    .filter((ext) => ext.length > 0);
  return exts.length > 0 ? exts : [".COM", ".EXE", ".BAT", ".CMD"];
}

function buildCandidates(
  basePath: string,
  execName: string,
  platform: NodeJS.Platform,
  pathExts: readonly string[],
): readonly string[] {
  if (platform !== "win32") {
    return [basePath];
  }

  const hasExt = path.win32.extname(execName).length > 0;
  const candidates: string[] = [];
  if (hasExt) {
    candidates.push(basePath);
  }
  for (const ext of pathExts) {
    candidates.push(`${basePath}${ext}`);
  }
  if (!hasExt) {
    // Also check the exact bare name in case it's a script/shim without extension.
    candidates.push(basePath);
  }
  return candidates;
}

export function detectCommand(
  command: string | null,
  deps?: AgentDetectionDeps,
): AgentDetectionResult {
  if (command === null) {
    return { detected: true, resolvedPath: null };
  }

  const exec = extractCommandExecutable(command);
  if (exec === null) {
    return { detected: false, resolvedPath: null };
  }

  const env = deps?.env ?? process.env;
  const platform = deps?.platform ?? process.platform;
  const isExecutable =
    deps?.isExecutableFile ?? ((filePath: string) => defaultIsExecutableFile(filePath, platform));
  const pathExts = platform === "win32" ? getWindowsPathExts(env) : [];
  const pathImpl = platform === "win32" ? path.win32 : path.posix;

  if (exec.includes("/") || exec.includes("\\")) {
    for (const candidate of buildCandidates(exec, exec, platform, pathExts)) {
      if (isExecutable(candidate)) {
        return { detected: true, resolvedPath: candidate };
      }
    }
    return { detected: false, resolvedPath: null };
  }

  const rawPath = getEnvCaseInsensitive(env, "PATH", platform);
  if (!rawPath) {
    return { detected: false, resolvedPath: null };
  }

  const separator = platform === "win32" ? ";" : ":";
  const dirs = rawPath.split(separator);

  for (const rawDir of dirs) {
    let dir = rawDir.trim();
    if (platform === "win32" && dir.startsWith('"') && dir.endsWith('"') && dir.length >= 2) {
      dir = dir.slice(1, -1).trim();
    }
    if (dir.length === 0) {
      continue;
    }

    const joined = pathImpl.join(dir, exec);
    for (const candidate of buildCandidates(joined, exec, platform, pathExts)) {
      if (isExecutable(candidate)) {
        return { detected: true, resolvedPath: candidate };
      }
    }
  }

  return { detected: false, resolvedPath: null };
}

export function detectAgentPresets(
  presets: readonly { readonly id: string; readonly command: string | null }[],
  deps?: AgentDetectionDeps,
): Record<string, AgentDetectionResult> {
  const results: Record<string, AgentDetectionResult> = {};
  for (const preset of presets) {
    results[preset.id] = detectCommand(preset.command, deps);
  }
  return results;
}
