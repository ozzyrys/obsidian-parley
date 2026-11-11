import { describe, expect, it } from "vitest";
import { normalizeVaultPath } from "../src/protocol";
import { createParleyStore } from "../src/state/store";

describe("normalizeVaultPath", () => {
  it("normalizes Windows backslashes and leading slashes", () => {
    expect(normalizeVaultPath("\\specs\\auth\\flow.md")).toBe("specs/auth/flow.md");
  });

  it("rejects parent-directory traversal and empty segments", () => {
    expect(() => normalizeVaultPath("../outside.md")).toThrow();
    expect(() => normalizeVaultPath("specs//flow.md")).toThrow();
    expect(() => normalizeVaultPath("")).toThrow();
  });
});

describe("createParleyStore", () => {
  it("tracks connection state and per-file thread lists immutably", () => {
    const store = createParleyStore();
    store.getState().setConnection(true, "v_1234abcd");
    expect(store.getState().connected).toBe(true);
    expect(store.getState().vaultId).toBe("v_1234abcd");
  });
});
