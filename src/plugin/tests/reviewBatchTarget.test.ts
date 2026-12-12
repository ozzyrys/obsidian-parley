import { describe, expect, it } from "vitest";
import { parseBatchTargetValue } from "../src/ui/ReviewBatchBar";

describe("parseBatchTargetValue (MIN-PLG-11)", () => {
  it("parses the well-formed option values", () => {
    expect(parseBatchTargetValue("headless")).toEqual({ kind: "headless" });
    expect(parseBatchTargetValue("existing:pty_123")).toEqual({ kind: "existing", sessionId: "pty_123" });
    expect(parseBatchTargetValue("spawn:custom_aider")).toEqual({ kind: "spawn", presetId: "custom_aider" });
  });

  it("splits on the first colon so ids containing colons survive", () => {
    expect(parseBatchTargetValue("existing:zone:a")).toEqual({ kind: "existing", sessionId: "zone:a" });
  });

  it("rejects malformed values instead of dispatching an empty id", () => {
    // The old fallback turned "spawn:" into { kind: "existing", sessionId: "" }.
    expect(parseBatchTargetValue("spawn:")).toBeNull();
    expect(parseBatchTargetValue("existing:")).toBeNull();
    expect(parseBatchTargetValue("bogus")).toBeNull();
    expect(parseBatchTargetValue(":abc")).toBeNull();
    expect(parseBatchTargetValue("")).toBeNull();
  });
});