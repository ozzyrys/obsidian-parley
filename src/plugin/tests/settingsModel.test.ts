import path from "node:path";
import { describe, expect, it, vi } from "vitest";
import {
  detectAgentPresets,
  detectCommand,
  extractCommandExecutable,
} from "../src/agentDetection";
import {
  BUILTIN_AGENT_PRESETS,
  DEFAULT_PARLEY_SETTINGS,
  DEFAULT_SIDE_PANEL_FONT_SIZE,
  SIDE_PANEL_FONT_SIZE_MAX,
  SIDE_PANEL_FONT_SIZE_MIN,
  getEnabledPresets,
  mergeParleySettings,
  pickDefaultPresetId,
  resolveDaemonBinaryPath,
} from "../src/settingsModel";

const exeName = process.platform === "win32" ? "parley.exe" : "parley";
const defaultRelative = path.join(".obsidian", "plugins", "parley", exeName);

describe("resolveDaemonBinaryPath (SEC-1)", () => {
  it("resolves the vault-relative default when no path is configured", () => {
    expect(resolveDaemonBinaryPath({ configuredPath: "", vaultBasePath: "C:/vault" })).toBe(
      path.resolve("C:/vault", defaultRelative),
    );
    expect(resolveDaemonBinaryPath({ vaultBasePath: "C:/vault" })).toBe(
      path.resolve("C:/vault", defaultRelative),
    );
  });

  it("treats blank and whitespace-only configured paths as unset", () => {
    const expected = path.resolve("C:/vault", defaultRelative);
    expect(resolveDaemonBinaryPath({ configuredPath: "   ", vaultBasePath: "C:/vault" })).toBe(
      expected,
    );
    expect(resolveDaemonBinaryPath({ configuredPath: "\t", vaultBasePath: "C:/vault" })).toBe(
      expected,
    );
  });

  it("resolves a relative configured path against the vault base", () => {
    expect(
      resolveDaemonBinaryPath({ configuredPath: "tools/parley.exe", vaultBasePath: "C:/vault" }),
    ).toBe(path.resolve("C:/vault", "tools/parley.exe"));
  });

  it("keeps an absolute configured path unchanged", () => {
    const absolute = process.platform === "win32" ? "D:\\tools\\parley.exe" : "/usr/local/bin/parley";
    expect(resolveDaemonBinaryPath({ configuredPath: absolute, vaultBasePath: "C:/vault" })).toBe(
      absolute,
    );
  });

  it("returns the default relative string when no vault base path is known", () => {
    expect(resolveDaemonBinaryPath({})).toBe(defaultRelative);
    expect(resolveDaemonBinaryPath({ configuredPath: "", vaultBasePath: null })).toBe(
      defaultRelative,
    );
  });

  it("returns a configured path as-is when no vault base path is known", () => {
    expect(resolveDaemonBinaryPath({ configuredPath: "  C:/tools/parley.exe  " })).toBe(
      "C:/tools/parley.exe",
    );
  });

  it("ignores PARLEY_BINARY_PATH", () => {
    vi.stubEnv("PARLEY_BINARY_PATH", "C:/elsewhere/parley.exe");
    try {
      expect(resolveDaemonBinaryPath({ vaultBasePath: "C:/vault" })).toBe(
        path.resolve("C:/vault", defaultRelative),
      );
    } finally {
      vi.unstubAllEnvs();
    }
  });
});

describe("agentDetection", () => {
  it("extracts executables from bare, argued, and quoted commands", () => {
    expect(extractCommandExecutable(null)).toBeNull();
    expect(extractCommandExecutable("   ")).toBeNull();
    expect(extractCommandExecutable("agy")).toBe("agy");
    expect(extractCommandExecutable("omp --profile fast")).toBe("omp");
    expect(extractCommandExecutable('"C:\\Program Files\\Agy\\agy.exe" --flag')).toBe(
      "C:\\Program Files\\Agy\\agy.exe",
    );
    expect(extractCommandExecutable("'/opt/my tools/claude' --verbose")).toBe(
      "/opt/my tools/claude",
    );
  });

  it("detects Windows executables via case-insensitive Path and PATHEXT", () => {
    const existing = new Set(["C:\\Tools\\agy.CMD", "C:\\Bin\\codex.EXE"]);
    const det = detectAgentPresets(
      [
        { id: "shell", command: null },
        { id: "agy", command: "agy" },
        { id: "codex", command: "codex --model o3" },
        { id: "claude", command: "claude" },
      ],
      {
        platform: "win32",
        env: {
          Path: '"C:\\Tools";C:\\Bin',
          PATHEXT: ".EXE;.CMD",
        },
        isExecutableFile: (filePath) => existing.has(filePath),
      },
    );

    expect(det.shell).toEqual({ detected: true, resolvedPath: null });
    expect(det.agy).toEqual({ detected: true, resolvedPath: "C:\\Tools\\agy.CMD" });
    expect(det.codex).toEqual({ detected: true, resolvedPath: "C:\\Bin\\codex.EXE" });
    expect(det.claude).toEqual({ detected: false, resolvedPath: null });
  });

  it("detects POSIX executables on PATH and explicit paths", () => {
    const existing = new Set(["/usr/local/bin/pi", "/opt/custom/agy"]);
    expect(
      detectCommand("pi", {
        platform: "linux",
        env: { PATH: "/usr/bin:/usr/local/bin" },
        isExecutableFile: (filePath) => existing.has(filePath),
      }),
    ).toEqual({ detected: true, resolvedPath: "/usr/local/bin/pi" });

    expect(
      detectCommand("/opt/custom/agy --flag", {
        platform: "linux",
        env: { PATH: "" },
        isExecutableFile: (filePath) => existing.has(filePath),
      }),
    ).toEqual({ detected: true, resolvedPath: "/opt/custom/agy" });
  });
});

describe("mergeParleySettings & agent presets", () => {
  it("includes Antigravity CLI (agy) in built-in presets", () => {
    const agy = BUILTIN_AGENT_PRESETS.find((p) => p.id === "agy");
    expect(agy).toBeDefined();
    expect(agy?.label).toBe("Antigravity CLI (agy)");
    expect(agy?.command).toBe("agy");
  });

  it("enables only detected built-ins + shell on fresh install and picks first detected alphabetically", () => {
    const detection = {
      shell: { detected: true, resolvedPath: null },
      agy: { detected: false, resolvedPath: null },
      claude: { detected: false, resolvedPath: null },
      codex: { detected: true, resolvedPath: "/usr/bin/codex" },
      copilot: { detected: false, resolvedPath: null },
      omp: { detected: true, resolvedPath: "/usr/bin/omp" },
      pi: { detected: false, resolvedPath: null },
    };

    const merged = mergeParleySettings(null, detection);
    expect(merged.defaultPresetId).toBe("codex");
    expect(getEnabledPresets(merged.agentPresets).map((p) => p.id)).toEqual([
      "shell",
      "codex",
      "omp",
    ]);
  });

  it("picks Antigravity CLI before Claude/Codex alphabetically when detected", () => {
    const detection = {
      shell: { detected: true, resolvedPath: null },
      agy: { detected: true, resolvedPath: "C:\\bin\\agy.exe" },
      claude: { detected: true, resolvedPath: "C:\\bin\\claude.exe" },
    };

    const merged = mergeParleySettings(undefined, detection);
    expect(merged.defaultPresetId).toBe("agy");
  });

  it("falls back to shell when no CLI agents are detected", () => {
    const detection = {
      shell: { detected: true, resolvedPath: null },
      agy: { detected: false, resolvedPath: null },
      claude: { detected: false, resolvedPath: null },
      codex: { detected: false, resolvedPath: null },
      copilot: { detected: false, resolvedPath: null },
      omp: { detected: false, resolvedPath: null },
      pi: { detected: false, resolvedPath: null },
    };

    const merged = mergeParleySettings(null, detection);
    expect(merged.defaultPresetId).toBe("shell");
    expect(getEnabledPresets(merged.agentPresets).map((p) => p.id)).toEqual(["shell"]);
  });

  it("preserves user force-enable on undetected agents and user disable on detected agents", () => {
    const detection = {
      shell: { detected: true, resolvedPath: null },
      agy: { detected: false, resolvedPath: null },
      claude: { detected: true, resolvedPath: "/usr/bin/claude" },
      codex: { detected: true, resolvedPath: "/usr/bin/codex" },
    };

    const merged = mergeParleySettings(
      {
        defaultPresetId: "claude",
        agentPresets: [
          { id: "agy", label: "Antigravity CLI (agy)", command: "agy", enabled: true },
          { id: "claude", label: "Claude Code (claude)", command: "claude", enabled: false },
          { id: "codex", label: "Codex (codex)", command: "codex", enabled: true },
        ],
      },
      detection,
    );

    expect(merged.agentPresets.find((p) => p.id === "agy")?.enabled).toBe(true);
    expect(merged.agentPresets.find((p) => p.id === "claude")?.enabled).toBe(false);
    // Saved default "claude" was disabled, so it falls back to detected enabled "codex" (not undetected "agy").
    expect(merged.defaultPresetId).toBe("codex");
    expect(getEnabledPresets(merged.agentPresets).map((p) => p.id)).toEqual([
      "shell",
      "agy",
      "codex",
    ]);
  });

  it("falls back to shell in pickDefaultPresetId when only undetected custom presets are enabled", () => {
    const presets = [
      { id: "shell", label: "PowerShell / Shell", command: null, builtIn: true, enabled: true },
      { id: "agy", label: "Antigravity CLI (agy)", command: "agy", builtIn: true, enabled: true },
    ];
    const detection = {
      shell: { detected: true, resolvedPath: null },
      agy: { detected: false, resolvedPath: null },
    };

    expect(pickDefaultPresetId(presets, detection)).toBe("shell");
  });
});

describe("sidePanelFontSize (appearance)", () => {
  it("falls back to the default when missing or not a finite number", () => {
    expect(mergeParleySettings({}).sidePanelFontSize).toBe(DEFAULT_SIDE_PANEL_FONT_SIZE);
    expect(mergeParleySettings(null).sidePanelFontSize).toBe(DEFAULT_SIDE_PANEL_FONT_SIZE);
    expect(mergeParleySettings({ sidePanelFontSize: "big" }).sidePanelFontSize).toBe(
      DEFAULT_SIDE_PANEL_FONT_SIZE,
    );
    expect(mergeParleySettings({ sidePanelFontSize: Number.NaN }).sidePanelFontSize).toBe(
      DEFAULT_SIDE_PANEL_FONT_SIZE,
    );
  });

  it("clamps out-of-range and fractional values", () => {
    expect(mergeParleySettings({ sidePanelFontSize: 4 }).sidePanelFontSize).toBe(
      SIDE_PANEL_FONT_SIZE_MIN,
    );
    expect(mergeParleySettings({ sidePanelFontSize: 99 }).sidePanelFontSize).toBe(
      SIDE_PANEL_FONT_SIZE_MAX,
    );
    expect(mergeParleySettings({ sidePanelFontSize: 13.6 }).sidePanelFontSize).toBe(14);
  });

  it("preserves a valid configured value", () => {
    expect(mergeParleySettings({ sidePanelFontSize: 17 }).sidePanelFontSize).toBe(17);
  });
});

describe("daemonLifecycle", () => {
  it("defaults to drain when missing or invalid", () => {
    expect(DEFAULT_PARLEY_SETTINGS.daemonLifecycle).toBe("drain");
    expect(mergeParleySettings({}).daemonLifecycle).toBe("drain");
    expect(mergeParleySettings(null).daemonLifecycle).toBe("drain");
    expect(mergeParleySettings(undefined).daemonLifecycle).toBe("drain");
    expect(mergeParleySettings({ daemonLifecycle: "bogus" }).daemonLifecycle).toBe("drain");
    expect(mergeParleySettings({ daemonLifecycle: 42 }).daemonLifecycle).toBe("drain");
    expect(mergeParleySettings({ daemonLifecycle: null }).daemonLifecycle).toBe("drain");
  });

  it("preserves each valid lifecycle value", () => {
    for (const value of ["kill", "drain", "persistent"] as const) {
      expect(mergeParleySettings({ daemonLifecycle: value }).daemonLifecycle).toBe(value);
    }
  });
});

describe("S2 persisted filter prefs", () => {
  it("defaults", () => {
    expect(DEFAULT_PARLEY_SETTINGS.sortOrder).toBe("updated_desc");
    expect(DEFAULT_PARLEY_SETTINGS.groupByFile).toBe(false);
    expect(DEFAULT_PARLEY_SETTINGS.selectedTags).toEqual([]);
    expect(DEFAULT_PARLEY_SETTINGS.excludedTags).toEqual([]);
    expect(mergeParleySettings(null).sortOrder).toBe("updated_desc");
  });
  it("round-trips valid prefs and rejects invalid ones", () => {
    const merged = mergeParleySettings({
      sortOrder: "document",
      groupByFile: true,
      selectedTags: ["bug", 42, "docs"],
      excludedTags: ["wontfix", "bug", 7],
    });
    expect(merged.sortOrder).toBe("document");
    expect(merged.groupByFile).toBe(true);
    expect(merged.selectedTags).toEqual(["bug", "docs"]);
    expect(merged.excludedTags).toEqual(["wontfix"]);
    expect(mergeParleySettings({ sortOrder: "bogus", groupByFile: "yes", selectedTags: "bug", excludedTags: "x" }).sortOrder).toBe("updated_desc");
    expect(mergeParleySettings({ sortOrder: "bogus", excludedTags: "x" }).excludedTags).toEqual([]);
    expect(mergeParleySettings({ sortOrder: "bogus" }).groupByFile).toBe(false);
  });
});

describe("resolveDaemonBinaryPath", () => {
  const exeName = process.platform === "win32" ? "parley.exe" : "parley";

  it("prefers bundled vault binary over PATH when present", () => {
    const vaultPath = path.resolve("/tmp/vault");
    const bundled = path.resolve(vaultPath, ".obsidian", "plugins", "parley", exeName);
    const onPathDir = path.resolve("/tmp/global-bin");
    const onPath = path.join(onPathDir, exeName);
    const resolved = resolveDaemonBinaryPath({
      vaultBasePath: vaultPath,
      pathEnv: onPathDir,
      exists: (p) => p === bundled || p === onPath,
    });
    expect(resolved).toBe(bundled);
  });

  it("falls back to PATH when bundled vault binary is missing", () => {
    const vaultPath = path.resolve("/tmp/vault");
    const onPathDir = path.resolve("/tmp/global-bin");
    const onPath = path.join(onPathDir, exeName);
    const resolved = resolveDaemonBinaryPath({
      vaultBasePath: vaultPath,
      pathEnv: `${path.resolve("/tmp/empty")}${path.delimiter}${onPathDir}`,
      exists: (p) => p === onPath,
    });
    expect(resolved).toBe(onPath);
  });

  it("returns default vault path when neither bundled nor PATH binary exists", () => {
    const vaultPath = path.resolve("/tmp/vault");
    const expected = path.resolve(vaultPath, ".obsidian", "plugins", "parley", exeName);
    const resolved = resolveDaemonBinaryPath({
      vaultBasePath: vaultPath,
      pathEnv: path.resolve("/tmp/empty"),
      exists: () => false,
    });
    expect(resolved).toBe(expected);
  });

  it("always respects an explicit configuredPath", () => {
    const vaultPath = path.resolve("/tmp/vault");
    const resolved = resolveDaemonBinaryPath({
      configuredPath: "custom/parley-bin",
      vaultBasePath: vaultPath,
      pathEnv: path.resolve("/tmp/global-bin"),
      exists: () => true,
    });
    expect(resolved).toBe(path.resolve(vaultPath, "custom/parley-bin"));
  });
});
