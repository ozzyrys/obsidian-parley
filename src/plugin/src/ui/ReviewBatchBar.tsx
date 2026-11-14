import { Notice } from "obsidian";
import { useMemo, useState } from "react";
import { useStore } from "zustand";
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
  const staged = useMemo(() => stageDrafts({ summaries, excludedDraftIds }), [summaries, excludedDraftIds]);
  const ptySessions = useStore(controller.store, (s) => s.ptySessions);
  const [expanded, setExpanded] = useState(false);
  const [autoSubmit, setAutoSubmit] = useState(controller.getDefaultAutoSubmit());
  const [targetValue, setTargetValue] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  if (staged.items.length === 0) {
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
    setBusy(true);
    try {
      let target: BatchTarget;
      if (isHeadless) {
        target = { kind: "headless" };
      } else {
        const separator = resolvedTargetValue.indexOf(":");
        const kind = separator > 0 ? resolvedTargetValue.slice(0, separator) : "";
        const id = separator > 0 ? resolvedTargetValue.slice(separator + 1) : "";
        target =
          kind === "spawn" && id.length > 0
            ? { kind: "spawn", presetId: id }
            : { kind: "existing", sessionId: id };
      }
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
        onClick={() => setExpanded((value) => !value)}
      >
        {staged.items.length} draft{staged.items.length === 1 ? "" : "s"} across{" "}
        {staged.fileCount} file{staged.fileCount === 1 ? "" : "s"}
        <span className="parley-batch-bar-caret">{expanded ? "▾" : "▸"}</span>
      </button>

      {expanded && (
        <div className="parley-batch-bar-body">
          <ul className="parley-batch-draft-list">
            {staged.items.map((summary) => (
              <li key={summary.thread.id} className="parley-batch-draft-item">
                <label>
                  <input
                    type="checkbox"
                    checked
                    onChange={() => controller.store.getState().toggleDraftStaged(summary.thread.id, false)}
                  />
                  <span className="parley-batch-draft-file">{summary.file_path}</span>
                </label>
              </li>
            ))}
          </ul>

          <div className="parley-batch-target-row">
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
          </div>

          <button
            type="button"
            className="parley-btn parley-batch-send"
            disabled={busy || resolvedTargetValue.length === 0}
            onClick={() => void handleSend()}
          >
            Send Batch to Agent
          </button>
        </div>
      )}
    </div>
  );
}
