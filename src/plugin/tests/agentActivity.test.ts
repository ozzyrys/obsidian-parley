import { describe, expect, it } from "vitest";
import type { PendingState, PtySessionInfoDto } from "../src/protocol";
import {
  ACTIVITY_WORKING_WINDOW_MS,
  SESSION_POLL_INTERVAL_MS,
  agentActivityState,
} from "../src/ui/agentActivity";

function makeSession(overrides: Partial<PtySessionInfoDto> = {}): PtySessionInfoDto {
  return {
    session_id: "pty-1",
    vault_id: "v1",
    label: "claude",
    working_directory: "C:\\vault",
    columns: 120,
    rows: 30,
    is_running: true,
    exit_code: null,
    created_at_utc: "2026-12-13T10:00:00Z",
    last_output_utc: "2026-12-13T10:00:00Z",
    ...overrides,
  };
}

function isoAgeMs(ageMs: number): string {
  return new Date(Date.now() - ageMs).toISOString();
}

describe("agentActivityState", () => {
  it("returns null for threads that are not pending_agent", () => {
    const session = makeSession({ last_output_utc: isoAgeMs(1_000) });
    for (const state of ["draft", "idle"] as PendingState[]) {
      expect(agentActivityState(state, "pty-1", session)).toBeNull();
    }
  });

  it("returns null when the pending thread has no PTY target (batch had none)", () => {
    const session = makeSession({ last_output_utc: isoAgeMs(1_000) });
    expect(agentActivityState("pending_agent", null, session)).toBeNull();
  });

  it("returns stale when the target session is missing from the store", () => {
    expect(agentActivityState("pending_agent", "pty-1", undefined)).toBe("stale");
  });

  it("returns stale when the target session is not running", () => {
    const session = makeSession({
      is_running: false,
      exit_code: 0,
      last_output_utc: isoAgeMs(1_000),
    });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("stale");
  });

  it("returns stale when the session has produced no output yet", () => {
    const session = makeSession({ last_output_utc: null });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("stale");
  });

  it("returns working for output inside the working window", () => {
    const session = makeSession({ last_output_utc: isoAgeMs(1_000) });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("working");
  });

  it("returns working for output exactly at the window boundary", () => {
    // age === window must still count as working (age <= window).
    const session = makeSession({
      last_output_utc: new Date(Date.now() - ACTIVITY_WORKING_WINDOW_MS).toISOString(),
    });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("working");
  });

  it("returns stale for output older than the working window", () => {
    const session = makeSession({
      last_output_utc: isoAgeMs(ACTIVITY_WORKING_WINDOW_MS + 1_000),
    });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("stale");
  });

  it("treats future timestamps (clock skew) as working", () => {
    const session = makeSession({
      last_output_utc: new Date(Date.now() + 60_000).toISOString(),
    });
    expect(agentActivityState("pending_agent", "pty-1", session)).toBe("working");
  });

  it("exposes the polling window and interval used by the controller", () => {
    expect(ACTIVITY_WORKING_WINDOW_MS).toBe(10_000);
    expect(SESSION_POLL_INTERVAL_MS).toBe(5_000);
  });
});