import { useMemo } from "react";
import { useStore } from "zustand";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import { ThreadCard, statusDotClass } from "./ThreadCard";
import { CheckIcon, CloseIcon, SendIcon, TrashIcon } from "./icons";

export interface InlineThreadCardProps {
  readonly filePath: string;
  readonly threadId: string;
  readonly controller: ParleyThreadsController;
}

/**
 * Live data bridge between the CM6 block widget (plain DOM, created by the
 * editor) and React: subscribes to the store slice directly so the card
 * re-renders on thread updates without CM6 rebuilding the widget.
 *
 * Renders the whole card chrome: header (title + resolve/delete/close icons)
 * plus the inline ThreadCard variant.
 */
export function InlineThreadCard({ filePath, threadId, controller }: InlineThreadCardProps) {
  // Stable slice only — zustand v5 re-subscribes on every change when a
  // selector returns a fresh reference (React error #185).
  const summaries = useStore(controller.store, (s) => s.vaultThreadSummaries);
  // In-flight dispatch guard: the store flag is set before the batch is even
  // queued, so double-clicks can't enqueue a second zero-draft batch.
  const isDispatching = useStore(
    controller.store,
    (s) => s.dispatchingThreadIds[threadId] === true,
  );

  const summary = useMemo(
    () => summaries.find((s) => s.file_path === filePath && s.thread.id === threadId),
    [summaries, filePath, threadId],
  );

  // Resolved/deleted threads drop out of the CM6 items set too; this guard
  // covers the brief window between the store update and the field re-push.
  if (!summary || summary.thread.status !== "open") {
    return null;
  }

  const thread = summary.thread;
  const hasDrafts = thread.messages.some((m) => m.delivery_state === "draft");

  return (
    <>
      <div className="parley-inline-thread-card-header">
        <span className={`parley-thread-dot ${statusDotClass(thread)}`} />
        <button
          type="button"
          className="parley-icon-btn"
          title="Resolve thread"
          aria-label="Resolve thread"
          onClick={() => void controller.setResolved(filePath, threadId, true)}
        >
          <CheckIcon />
        </button>
        <button
          type="button"
          className="parley-icon-btn parley-icon-btn-danger"
          title="Delete thread"
          aria-label="Delete thread"
          onClick={() => void controller.deleteThread(filePath, threadId)}
        >
          <TrashIcon />
        </button>
        {hasDrafts && (
          <button
            type="button"
            className="parley-icon-btn parley-inline-thread-card-send"
            title="Send all drafts in this thread to the agent"
            aria-label="Send thread to agent"
            disabled={thread.pending_state === "pending_agent" || isDispatching}
            onClick={() => void controller.sendThreadBatch(thread.id)}
          >
            <SendIcon />
          </button>
        )}
        <button
          type="button"
          className="parley-icon-btn parley-inline-thread-card-close"
          title="Close card"
          aria-label="Close thread card"
          onClick={() => controller.closeInlineThread(filePath)}
        >
          <CloseIcon />
        </button>
      </div>
      <div className="parley-inline-thread-card-body">
        <ThreadCard summary={summary} isSelected={false} controller={controller} inline />
      </div>
    </>
  );
}
