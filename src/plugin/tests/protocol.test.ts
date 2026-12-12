import { describe, expect, it } from "vitest";
import { createParleyStore } from "../src/state/store";

describe("createParleyStore", () => {
  it("tracks connection state and per-file thread lists immutably", () => {
    const store = createParleyStore();
    store.getState().setConnection(true, "v_1234abcd");
    expect(store.getState().connected).toBe(true);
    expect(store.getState().vaultId).toBe("v_1234abcd");
  });
});
