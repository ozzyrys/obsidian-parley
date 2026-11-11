import { existsSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { resolveAppDataRoot } from "./daemon/client";

export interface AgentPreset {
  readonly id: string;
  readonly label: string;
  /**
   * Command string passed to `POST /v1/pty/sessions` (`null` / empty uses default OS shell, e.g. pwsh -NoLogo).
   */
  readonly command: string | null;
  readonly builtIn: boolean;
}

export interface ParleyPluginSettings {
  readonly daemonBinaryPath: string;
  readonly autoSubmitBatch: boolean;
  readonly defaultPresetId: string;
  readonly agentPresets: readonly AgentPreset[];
}

export const BUILTIN_AGENT_PRESETS: readonly AgentPreset[] = [
  {
    id: "shell",
    label: "PowerShell / Shell",
    command: null,
    builtIn: true,
  },
  {
    id: "omp",
    label: "OMP (omp)",
    command: "omp",
    builtIn: true,
  },
  {
    id: "pi",
    label: "Pi (pi)",
    command: "pi",
    builtIn: true,
  },
  {
    id: "copilot",
    label: "GitHub Copilot (copilot)",
    command: "copilot",
    builtIn: true,
  },
  {
    id: "claude",
    label: "Claude Code (claude)",
    command: "claude",
    builtIn: true,
  },
  {
    id: "codex",
    label: "Codex (codex)",
    command: "codex",
    builtIn: true,
  },
];

export const DEFAULT_PARLEY_SETTINGS: ParleyPluginSettings = {
  daemonBinaryPath: "",
  autoSubmitBatch: true,
  defaultPresetId: "shell",
  agentPresets: BUILTIN_AGENT_PRESETS,
};

export function mergeParleySettings(raw: unknown): ParleyPluginSettings {
  if (typeof raw !== "object" || raw === null) {
    return DEFAULT_PARLEY_SETTINGS;
  }

  const daemonBinaryPath =
    "daemonBinaryPath" in raw && typeof raw.daemonBinaryPath === "string"
      ? raw.daemonBinaryPath
      : "";
  const autoSubmitBatch =
    "autoSubmitBatch" in raw && typeof raw.autoSubmitBatch === "boolean"
      ? raw.autoSubmitBatch
      : true;
  const defaultPresetId =
    "defaultPresetId" in raw &&
    typeof raw.defaultPresetId === "string" &&
    raw.defaultPresetId.length > 0
      ? raw.defaultPresetId
      : "shell";

  const customPresets: AgentPreset[] = [];
  const builtInOverrides = new Map<string, { label: string; command: string | null }>();

  if ("agentPresets" in raw && Array.isArray(raw.agentPresets)) {
    for (const entry of raw.agentPresets) {
      if (typeof entry !== "object" || entry === null) {
        continue;
      }
      const id = "id" in entry && typeof entry.id === "string" ? entry.id.trim() : "";
      const label = "label" in entry && typeof entry.label === "string" ? entry.label.trim() : "";
      const cmdRaw = "command" in entry ? entry.command : null;
      const command =
        typeof cmdRaw === "string" && cmdRaw.trim().length > 0 ? cmdRaw.trim() : null;
      if (!id || !label) {
        continue;
      }
      const matchingBuiltIn = BUILTIN_AGENT_PRESETS.find((b) => b.id === id);
      if (matchingBuiltIn) {
        builtInOverrides.set(id, { label, command });
      } else {
        customPresets.push({
          id,
          label,
          command,
          builtIn: false,
        });
      }
    }
  }

  const mergedBuiltIns = BUILTIN_AGENT_PRESETS.map((preset) => {
    const override = builtInOverrides.get(preset.id);
    return override
      ? {
          ...preset,
          label: override.label,
          command: override.command,
        }
      : preset;
  });

  const allPresets = [...mergedBuiltIns, ...customPresets];
  const resolvedDefaultId = allPresets.some((p) => p.id === defaultPresetId)
    ? defaultPresetId
    : "shell";

  return {
    daemonBinaryPath,
    autoSubmitBatch,
    defaultPresetId: resolvedDefaultId,
    agentPresets: allPresets,
  };
}

export function resolveDaemonBinaryPath(options: {
  readonly configuredPath?: string;
  readonly pluginDir?: string | null;
  readonly vaultBasePath?: string | null;
}): string {
  const configured = options.configuredPath?.trim() ?? "";
  if (configured.length > 0) {
    return configured;
  }

  const envPath = process.env["PARLEY_BINARY_PATH"]?.trim() ?? "";
  if (envPath.length > 0 && existsSync(envPath)) {
    return envPath;
  }

  const exeName = process.platform === "win32" ? "parley.exe" : "parley";
  const candidatePaths: string[] = [];

  if (options.pluginDir) {
    candidatePaths.push(path.join(options.pluginDir, exeName));
    candidatePaths.push(path.join(options.pluginDir, "bin", exeName));
  }

  candidatePaths.push(path.join(resolveAppDataRoot(), "bin", exeName));
  candidatePaths.push(path.join(os.homedir(), ".parley", "bin", exeName));

  const searchRoots = [options.pluginDir, options.vaultBasePath].filter(
    (p): p is string => typeof p === "string" && p.length > 0,
  );
  for (const startDir of searchRoots) {
    let dir = startDir;
    for (let depth = 0; depth < 5; depth++) {
      candidatePaths.push(
        path.join(dir, "src", "daemon", "Parley.Cli", "bin", "Release", "net10.0", exeName),
        path.join(dir, "src", "daemon", "Parley.Cli", "bin", "Debug", "net10.0", exeName),
      );
      const parent = path.dirname(dir);
      if (parent === dir) {
        break;
      }
      dir = parent;
    }
  }

  const pathEnv = process.env["PATH"] ?? "";
  for (const dir of pathEnv.split(path.delimiter)) {
    const trimmed = dir.trim();
    if (trimmed.length > 0) {
      candidatePaths.push(path.join(trimmed, exeName));
    }
  }

  for (const candidate of candidatePaths) {
    try {
      if (existsSync(candidate)) {
        return candidate;
      }
    } catch {
      // Ignore inaccessible directories on PATH.
    }
  }

  return exeName;
}
