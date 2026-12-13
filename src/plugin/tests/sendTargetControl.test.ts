import { describe, expect, it } from "vitest";
import {
  buildSendTargetOptions,
  resolveAutoSendTarget,
  resolveSendTargetValue,
} from "../src/ui/SendTargetControl";

const sessions = [
  { session_id: "pty_1", label: "Agent 1", is_running: true },
  { session_id: "pty_2", label: "Stopped agent", is_running: false },
];
const presets = [{ id: "custom_aider", label: "Aider" }];

describe("buildSendTargetOptions", () => {
  it("leads with the default option and ends with headless", () => {
    const options = buildSendTargetOptions(sessions, presets);
    expect(options[0]).toEqual({ value: "default", label: "Default agent" });
    expect(options[options.length - 1]?.value).toBe("headless");
    expect(buildSendTargetOptions(sessions, presets, "custom_aider")[0]).toEqual({
      value: "default",
      label: "Default agent (Aider)",
    });
  });

  it("lists only running sessions and one spawn entry per preset", () => {
    const options = buildSendTargetOptions(sessions, presets);
    expect(options).toContainEqual({ value: "existing:pty_1", label: "Agent 1" });
    expect(options.some((option) => option.value === "existing:pty_2")).toBe(false);
    expect(options).toContainEqual({ value: "spawn:custom_aider", label: "New: Aider" });
  });
});

describe("resolveSendTargetValue", () => {
  it("maps the picker values to dispatch targets", () => {
    expect(resolveSendTargetValue("default")).toBe("default");
    expect(resolveSendTargetValue("headless")).toEqual({ kind: "headless" });
    expect(resolveSendTargetValue("existing:pty_1")).toEqual({
      kind: "existing",
      sessionId: "pty_1",
    });
    expect(resolveSendTargetValue("spawn:custom_aider")).toEqual({
      kind: "spawn",
      presetId: "custom_aider",
    });
  });

  it("rejects malformed values instead of dispatching empty ids", () => {
    expect(resolveSendTargetValue("existing:")).toBeNull();
    expect(resolveSendTargetValue("garbage")).toBeNull();
  });
});

describe("resolveAutoSendTarget", () => {
  it("prefers a running session and falls back to the default preset", () => {
    expect(
      resolveAutoSendTarget([{ session_id: "pty_1", is_running: true }], "omp"),
    ).toEqual({ kind: "existing", sessionId: "pty_1" });
    expect(
      resolveAutoSendTarget([{ session_id: "pty_2", is_running: false }], "omp"),
    ).toEqual({ kind: "spawn", presetId: "omp" });
    expect(resolveAutoSendTarget([], "omp")).toEqual({
      kind: "spawn",
      presetId: "omp",
    });
  });
});