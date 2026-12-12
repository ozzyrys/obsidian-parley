import path from "node:path";
import { describe, expect, it, vi } from "vitest";
import { resolveDaemonBinaryPath } from "../src/settingsModel";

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
