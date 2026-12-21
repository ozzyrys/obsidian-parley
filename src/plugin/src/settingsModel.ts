import { existsSync } from "node:fs";
import path from "node:path";
import type { AgentDetectionResult } from "./agentDetection";
import type { SidebarScope, SortOrder, StatusFilter } from "./state/store";

export type { AgentDetectionResult };

export interface AgentPreset {
  readonly id: string;
  readonly label: string;
  /**
   * Command string passed to `POST /v1/pty/sessions` (`null` / empty uses default OS shell, e.g. pwsh -NoLogo).
   */
  readonly command: string | null;
  readonly builtIn: boolean;
  readonly enabled: boolean;
}

/** Appearance: sidebar thread text size, in px (consumed as --parley-thread-font-size in styles.css). */
export const SIDE_PANEL_FONT_SIZE_MIN = 11;
export const SIDE_PANEL_FONT_SIZE_MAX = 20;
export const DEFAULT_SIDE_PANEL_FONT_SIZE = 15;

export function clampSidePanelFontSize(value: number): number {
  return Math.min(
    SIDE_PANEL_FONT_SIZE_MAX,
    Math.max(SIDE_PANEL_FONT_SIZE_MIN, Math.round(value)),
  );
}

/**
 * How `parley serve` decides to stop itself when the Obsidian UI disconnects:
 * - "kill": stop as soon as the UI client is gone.
 * - "drain" (default): stay alive while in-flight agent work exists, then stop
 *   after the idle timeout (hard-capped after UI absence).
 * - "persistent": keep running regardless of UI presence.
 */
export type DaemonLifecycle = "kill" | "drain" | "persistent";

export const DAEMON_LIFECYCLE_VALUES: readonly DaemonLifecycle[] = ["kill", "drain", "persistent"];
export const DEFAULT_DAEMON_LIFECYCLE: DaemonLifecycle = "drain";

export function parseDaemonLifecycle(value: unknown): DaemonLifecycle {
  if (
    typeof value === "string" &&
    (DAEMON_LIFECYCLE_VALUES as readonly string[]).includes(value)
  ) {
    return value as DaemonLifecycle;
  }
  return DEFAULT_DAEMON_LIFECYCLE;
}

export interface ParleyPluginSettings {
  readonly daemonBinaryPath: string;
  readonly daemonLifecycle: DaemonLifecycle;
  readonly autoSubmitBatch: boolean;
  readonly autosyncOpenThreads: boolean;
  readonly sidebarScope: SidebarScope;
  readonly statusFilter: StatusFilter;
  readonly sortOrder: SortOrder;
  readonly groupByFile: boolean;
  readonly selectedTags: readonly string[];
  readonly excludedTags: readonly string[];
  readonly sidePanelFontSize: number;
  readonly defaultPresetId: string;
  readonly agentPresets: readonly AgentPreset[];
}

export const BUILTIN_AGENT_PRESETS: readonly AgentPreset[] = [
  {
    id: "shell",
    label: "PowerShell / Shell",
    command: null,
    builtIn: true,
    enabled: true,
  },
  {
    id: "agy",
    label: "Antigravity CLI (agy)",
    command: "agy",
    builtIn: true,
    enabled: true,
  },
  {
    id: "claude",
    label: "Claude Code (claude)",
    command: "claude",
    builtIn: true,
    enabled: true,
  },
  {
    id: "codex",
    label: "Codex (codex)",
    command: "codex",
    builtIn: true,
    enabled: true,
  },
  {
    id: "copilot",
    label: "GitHub Copilot (copilot)",
    command: "copilot",
    builtIn: true,
    enabled: true,
  },
  {
    id: "omp",
    label: "OMP (omp)",
    command: "omp",
    builtIn: true,
    enabled: true,
  },
  {
    id: "pi",
    label: "Pi (pi)",
    command: "pi",
    builtIn: true,
    enabled: true,
  },
];

export const DEFAULT_PARLEY_SETTINGS: ParleyPluginSettings = {
  daemonBinaryPath: "",
  daemonLifecycle: DEFAULT_DAEMON_LIFECYCLE,
  autoSubmitBatch: true,
  autosyncOpenThreads: false,
  sidebarScope: "vault",
  statusFilter: "open",
  sortOrder: "updated_desc",
  groupByFile: false,
  selectedTags: [],
  excludedTags: [],
  sidePanelFontSize: DEFAULT_SIDE_PANEL_FONT_SIZE,
  defaultPresetId: "shell",
  agentPresets: BUILTIN_AGENT_PRESETS,
};

export function getEnabledPresets(presets: readonly AgentPreset[]): readonly AgentPreset[] {
  return presets.filter((p) => p.enabled);
}

export function pickDefaultPresetId(
  presets: readonly AgentPreset[],
  detection?: Readonly<Record<string, AgentDetectionResult>>,
): string {
  const candidates = presets
    .filter((p) => p.enabled && p.id !== "shell")
    .filter((p) => (detection ? detection[p.id]?.detected === true : true))
    .sort((a, b) => a.label.localeCompare(b.label, undefined, { sensitivity: "base" }));

  if (candidates.length > 0) {
    return candidates[0]!.id;
  }

  const shellPreset = presets.find((p) => p.id === "shell" && p.enabled);
  if (shellPreset) {
    return shellPreset.id;
  }

  const firstEnabled = presets.find((p) => p.enabled);
  return firstEnabled?.id ?? "shell";
}

const SIDEBAR_STATUS_FILTER_VALUES: readonly string[] = [
  "open",
  "drafts",
  "pending_agent",
  "unread",
  "all",
];

const SORT_ORDER_VALUES: readonly string[] = ["updated_desc", "updated_asc", "document"];

export function mergeParleySettings(
  raw: unknown,
  detection?: Readonly<Record<string, AgentDetectionResult>>,
): ParleyPluginSettings {
  if (typeof raw !== "object" || raw === null) {
    const mergedBuiltIns = BUILTIN_AGENT_PRESETS.map((preset) => ({
      ...preset,
      enabled:
        preset.id === "shell"
          ? true
          : detection
            ? Boolean(detection[preset.id]?.detected)
            : preset.enabled,
    }));

    return {
      ...DEFAULT_PARLEY_SETTINGS,
      defaultPresetId: pickDefaultPresetId(mergedBuiltIns, detection),
      agentPresets: mergedBuiltIns,
    };
  }

  const daemonBinaryPath =
    "daemonBinaryPath" in raw && typeof raw.daemonBinaryPath === "string"
      ? raw.daemonBinaryPath
      : "";
  const daemonLifecycle = parseDaemonLifecycle(
    "daemonLifecycle" in raw ? raw.daemonLifecycle : undefined,
  );
  const autoSubmitBatch =
    "autoSubmitBatch" in raw && typeof raw.autoSubmitBatch === "boolean"
      ? raw.autoSubmitBatch
      : true;
  const autosyncOpenThreads =
    "autosyncOpenThreads" in raw && typeof raw.autosyncOpenThreads === "boolean"
      ? raw.autosyncOpenThreads
      : DEFAULT_PARLEY_SETTINGS.autosyncOpenThreads;
  const sidebarScope =
    "sidebarScope" in raw &&
    (raw.sidebarScope === "vault" || raw.sidebarScope === "active_file")
      ? raw.sidebarScope
      : DEFAULT_PARLEY_SETTINGS.sidebarScope;
  const statusFilter =
    "statusFilter" in raw &&
    typeof raw.statusFilter === "string" &&
    (SIDEBAR_STATUS_FILTER_VALUES as readonly string[]).includes(raw.statusFilter)
      ? (raw.statusFilter as StatusFilter)
      : DEFAULT_PARLEY_SETTINGS.statusFilter;
  const sidePanelFontSize =
    "sidePanelFontSize" in raw &&
    typeof raw.sidePanelFontSize === "number" &&
    Number.isFinite(raw.sidePanelFontSize)
      ? clampSidePanelFontSize(raw.sidePanelFontSize)
      : DEFAULT_PARLEY_SETTINGS.sidePanelFontSize;
  const sortOrder =
    "sortOrder" in raw && typeof raw.sortOrder === "string" && SORT_ORDER_VALUES.includes(raw.sortOrder)
      ? (raw.sortOrder as SortOrder)
      : DEFAULT_PARLEY_SETTINGS.sortOrder;
  const groupByFile =
    "groupByFile" in raw && typeof raw.groupByFile === "boolean"
      ? raw.groupByFile
      : DEFAULT_PARLEY_SETTINGS.groupByFile;
  const selectedTags =
    "selectedTags" in raw && Array.isArray(raw.selectedTags)
      ? raw.selectedTags.filter((t): t is string => typeof t === "string" && t.length > 0)
      : DEFAULT_PARLEY_SETTINGS.selectedTags;
  const excludedTags =
    "excludedTags" in raw && Array.isArray(raw.excludedTags)
      ? raw.excludedTags.filter(
          (t): t is string => typeof t === "string" && t.length > 0 && !selectedTags.includes(t),
        )
      : DEFAULT_PARLEY_SETTINGS.excludedTags;

  const rawDefaultPresetId =
    "defaultPresetId" in raw &&
    typeof raw.defaultPresetId === "string" &&
    raw.defaultPresetId.length > 0
      ? raw.defaultPresetId
      : null;

  const customPresets: AgentPreset[] = [];
  const builtInOverrides = new Map<
    string,
    { label: string; command: string | null; enabled: boolean | undefined }
  >();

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
      const enabled =
        "enabled" in entry && typeof entry.enabled === "boolean" ? entry.enabled : undefined;
      if (!id || !label) {
        continue;
      }
      const matchingBuiltIn = BUILTIN_AGENT_PRESETS.find((b) => b.id === id);
      if (matchingBuiltIn) {
        builtInOverrides.set(id, { label, command, enabled });
      } else {
        customPresets.push({
          id,
          label,
          command,
          builtIn: false,
          enabled: enabled ?? true,
        });
      }
    }
  }

  const mergedBuiltIns = BUILTIN_AGENT_PRESETS.map((preset) => {
    const override = builtInOverrides.get(preset.id);
    const defaultEnabled =
      preset.id === "shell"
        ? true
        : detection
          ? Boolean(detection[preset.id]?.detected)
          : preset.enabled;

    return override
      ? {
          ...preset,
          label: override.label,
          command: override.command,
          enabled: override.enabled ?? defaultEnabled,
        }
      : {
          ...preset,
          enabled: defaultEnabled,
        };
  });

  const allPresets = [...mergedBuiltIns, ...customPresets];
  const resolvedDefaultId =
    rawDefaultPresetId !== null &&
    allPresets.some((p) => p.id === rawDefaultPresetId && p.enabled)
      ? rawDefaultPresetId
      : pickDefaultPresetId(allPresets, detection);

  return {
    daemonBinaryPath,
    daemonLifecycle,
    autoSubmitBatch,
    autosyncOpenThreads,
    sidebarScope,
    statusFilter,
    sidePanelFontSize,
    sortOrder,
    groupByFile,
    selectedTags,
    excludedTags,
    defaultPresetId: resolvedDefaultId,
    agentPresets: allPresets,
  };
}

export function resolveDaemonBinaryPath(options: {
  readonly configuredPath?: string;
  readonly vaultBasePath?: string | null;
  readonly pathEnv?: string | null;
  readonly exists?: (filePath: string) => boolean;
}): string {
  const configured = options.configuredPath?.trim() ?? "";
  const vaultBasePath = options.vaultBasePath?.trim() ?? "";
  const exeName = process.platform === "win32" ? "parley.exe" : "parley";
  const defaultRelative = path.join(".obsidian", "plugins", "parley", exeName);

  if (configured.length > 0) {
    return vaultBasePath.length > 0 ? path.resolve(vaultBasePath, configured) : configured;
  }

  const defaultPath =
    vaultBasePath.length > 0 ? path.resolve(vaultBasePath, defaultRelative) : defaultRelative;
  const checkExists = options.exists ?? existsSync;
  if (checkExists(defaultPath)) {
    return defaultPath;
  }

  const rawPath = options.pathEnv !== undefined ? options.pathEnv : process.env.PATH;
  if (rawPath) {
    for (const dir of rawPath.split(path.delimiter)) {
      const trimmed = dir.trim();
      if (trimmed.length === 0) continue;
      const candidate = path.join(trimmed, exeName);
      if (checkExists(candidate)) {
        return candidate;
      }
    }
  }

  return defaultPath;
}
