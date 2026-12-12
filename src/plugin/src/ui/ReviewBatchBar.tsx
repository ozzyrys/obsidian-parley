import { Notice } from "obsidian";
import { useMemo, useState } from "react";
import { useStore } from "zustand";
import { formatAnchorRange } from "./anchorLabel";
import { SendIcon } from "./icons";
import { stageDrafts } from "../state/store";
import type { BatchTarget, ParleyThreadsController } from "./ThreadsSidebar";

export interface ReviewBatchBarProps {
  readonly controller: ParleyThreadsController;
}

export function ReviewBatchBar({ controller }: ReviewBatchBarProps) {
  // Stable slices only; see ThreadsSidebar for why derived selectors can't
  // be passed straight to zustand v5's useStore.
  const summaries = useStore(controller.store, (s) => s.vaultThreadSummaries);
  const excludedDraftIds = useStore(controller.store, (s) => s.excludedDraftIds);
  const allOpenDrafts = useMemo(
    () =>
      summaries.filter(
        (s) => s.thread.pending_state === "draft" && s.thread.status === "open",
      ),
    [summaries],
  );
  const staged = useMemo(
    () => stageDrafts({ summaries, excludedDraftIds }),
    [summaries, excludedDraftIds],
  );
  const ptySessions = useStore(controller.store, (s) => s.ptySessions);
  const [expanded, setExpanded] = useState(true);
  const [autoSubmit, setAutoSubmit] = useState(controller.getDefaultAutoSubmit());
  const [targetValue, setTargetValue] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  if (allOpenDrafts.length === 0) {
    return null;
  }

  const runningSessions = ptySessions.filter((s) => s.is_running);
  const presets = controller.getPresets();
  const options: Array<{ value: string; label: string }> = [
    ...runningSessions.map((session) => ({ value: `existing:${session.session_id}`, label: session.label })),
    ...presets.map((preset) => ({ value: `spawn:${preset.id}`, label: `New: ${preset.label}` })),
    { value: "headless", label: "External Watcher / MCP (no terminal)" },
  ];

  const firstOption = options.length > 0 ? options[0] : undefined;
  const resolvedTargetValue =
    targetValue !== null && options.some((option) => option.value === targetValue)
      ? targetValue
      : (firstOption?.value ?? "");

  const isHeadless = resolvedTargetValue === "headless";
  const handleSend = async () => {
    if (resolvedTargetValue.length === 0 || staged.items.length === 0) {
      return;
    }
    // MIN-PLG-11: a malformed option value must never dispatch an empty
    // sessionId/presetId to the daemon.
    const target = parseBatchTargetValue(resolvedTargetValue);
    if (target === null) {
      new Notice("Batch target is no longer valid — pick another session or preset.");
      return;
    }
    setBusy(true);
    try {
      await controller.dispatchBatch(
        staged.items.map((summary) => summary.thread.id),
        target,
        isHeadless ? false : autoSubmit,
      );
    } catch (error) {
      new Notice(`Send batch failed: ${error instanceof Error ? error.message : String(error)}`, 10_000);
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="parley-batch-bar">
      <button
        type="button"
        className="parley-batch-bar-header"
        aria-expanded={expanded}
        onClick={() => setExpanded((value) => !value)}
      >
        <span>
          {staged.items.length} draft{staged.items.length === 1 ? "" : "s"} across{" "}
          {staged.fileCount} file{staged.fileCount === 1 ? "" : "s"}
        </span>
        <span className="parley-batch-bar-caret">{expanded ? "▾" : "▸"}</span>
      </button>

      {expanded && (
        <div className="parley-batch-bar-body">
          <ul className="parley-batch-draft-list">
            {allOpenDrafts.map((summary) => {
              const checked = excludedDraftIds[summary.thread.id] !== true;
              const anchorDetail =
                summary.thread.anchor.kind === "file"
                  ? "File note"
                  : formatAnchorRange(summary.thread.anchor);
              return (
                <li key={summary.thread.id} className="parley-batch-draft-item">
                  <label>
                    <input
                      type="checkbox"
                      checked={checked}
                      onChange={() =>
                        controller.store.getState().toggleDraftStaged(summary.thread.id)
                      }
                    />
                    <span
                      className="parley-batch-draft-file"
                      title={`${summary.file_path} · ${anchorDetail}`}
                    >
                      {summary.file_path} · {anchorDetail}
                    </span>
                  </label>
                </li>
              );
            })}
          </ul>

          <div className="parley-batch-footer-row">
            <select
              className="parley-select"
              value={resolvedTargetValue}
              onChange={(event) => setTargetValue(event.target.value)}
              disabled={busy || options.length === 0}
            >
              {options.map((option) => (
                <option key={option.value} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>

            {!isHeadless && (
              <label className="parley-batch-autosubmit">
                <input
                  type="checkbox"
                  checked={autoSubmit}
                  onChange={(event) => setAutoSubmit(event.target.checked)}
                />
                Auto-submit
              </label>
            )}

            <button
              type="button"
              className="parley-btn parley-btn-primary mod-cta parley-batch-send"
              disabled={busy || staged.items.length === 0 || resolvedTargetValue.length === 0}
              onClick={() => void handleSend()}
            >
              <SendIcon size={13} /> Send Batch
            </button>
          </div>
        </div>
      )}
    </div>
  );
}

/**
 * Parses a batch-target option value (`existing:<id>`, `spawn:<presetId>`,
 * `headless`). Returns null for malformed values instead of silently
 * dispatching an empty id (MIN-PLG-11).
 */
export function parseBatchTargetValue(value: string): BatchTarget | null {
  if (value === "headless") {
    return { kind: "headless" };
  }
  const separator = value.indexOf(":");
  if (separator <= 0) {
    return null;
  }
  const kind = value.slice(0, separator);
  const id = value.slice(separator + 1);
  if (id.length === 0) {
    return null;
  }
  if (kind === "spawn") {
    return { kind: "spawn", presetId: id };
  }
  if (kind === "existing") {
    return { kind: "existing", sessionId: id };
  }
  return null;
}
