import path from "node:path";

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
  readonly vaultBasePath?: string | null;
}): string {
  const configured = options.configuredPath?.trim() ?? "";
  const vaultBasePath = options.vaultBasePath?.trim() ?? "";
  const exeName = process.platform === "win32" ? "parley.exe" : "parley";
  const defaultRelative = path.join(".obsidian", "plugins", "parley", exeName);

  if (vaultBasePath.length === 0) {
    return configured.length > 0 ? configured : defaultRelative;
  }

  return path.resolve(vaultBasePath, configured.length > 0 ? configured : defaultRelative);
}
