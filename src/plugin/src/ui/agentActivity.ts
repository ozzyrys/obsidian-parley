import type { PendingState, PtySessionInfoDto } from "../protocol";

/** Output younger than this counts as "the agent is working". */
export const ACTIVITY_WORKING_WINDOW_MS = 10_000;

/** How often PTY sessions are refreshed while a pending_agent thread exists. */
export const SESSION_POLL_INTERVAL_MS = 5_000;

export type AgentActivity = "working" | "stale" | null;

/**
 * Liveness estimate for a pending_agent thread, derived from the target PTY
 * session's last output timestamp. Per-session granularity and deliberately
 * rough: any output on the session counts (shell noise included), so false
 * positives/negatives are accepted by design.
 */
export function agentActivityState(
  threadPendingState: PendingState,
  targetSessionId: string | null,
  session: PtySessionInfoDto | undefined,
): AgentActivity {
  if (threadPendingState !== "pending_agent") {
    return null;
  }
  if (!targetSessionId) {
    // Batch had no PTY target (e.g. headless dispatch) — nothing to watch.
    return null;
  }
  if (!session || !session.is_running) {
    return "stale";
  }
  if (session.last_output_utc === null) {
    return "stale";
  }
  const age = Date.now() - Date.parse(session.last_output_utc);
  // Negative ages (clock skew) count as working.
  return age <= ACTIVITY_WORKING_WINDOW_MS ? "working" : "stale";
}