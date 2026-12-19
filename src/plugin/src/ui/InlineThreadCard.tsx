import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import { formatAnchorRange, isAnchorUnhealthy, shortFilePath } from "./anchorLabel";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import {
  AgentActivityBadge,
  ThreadCard,
  ThreadTagEditor,
  ThreadTagsRow,
  statusDotClass,
} from "./ThreadCard";
import { AlertTriangleIcon, CheckIcon, CloseIcon, TagIcon, TrashIcon } from "./icons";
import { ImageRegionThumb } from "./ImageRegionThumb";
import { SendTargetControl } from "./SendTargetControl";

export interface InlineThreadCardProps {
  readonly filePath: string;
  readonly threadId: string;
  readonly controller: ParleyThreadsController;
  /**
   * Overrides the header close button (the image-region overlay hosts the
   * card in its own React tree and closes per-leaf state, not the CM6
   * inline-thread effect).
   */
  readonly onCloseRequest?: () => void;
}

/**
 * Live data bridge between the CM6 block widget (plain DOM, created by the
 * editor) and React: subscribes to the store slice directly so the card
 * re-renders on thread updates without CM6 rebuilding the widget.
 *
 * Renders the whole card chrome: header (status + line ref + actions | close)
 * plus the inline ThreadCard variant.
 */
export function InlineThreadCard({ filePath, threadId, controller, onCloseRequest }: InlineThreadCardProps) {
  // Stable slice only — zustand v5 re-subscribes on every change when a
  // selector returns a fresh reference (React error #185).
  const summaries = useStore(controller.store, (s) => s.vaultThreadSummaries);
  // In-flight dispatch guard: the store flag is set before the batch is even
  // queued, so double-clicks can't enqueue a second zero-draft batch.
  const isDispatching = useStore(
    controller.store,
    (s) => s.dispatchingThreadIds[threadId] === true,
  );
  const [busyAction, setBusyAction] = useState<"resolve" | "delete" | "tags-save" | null>(null);
  const [editingTags, setEditingTags] = useState(false);

  useEffect(() => {
    setEditingTags(false);
  }, [threadId]);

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
  const unhealthy = isAnchorUnhealthy(thread.anchor);

  const runHeaderAction = (
    name: "resolve" | "delete" | "tags-save",
    action: () => Promise<void>,
  ) => {
    if (busyAction !== null) {
      return;
    }
    setBusyAction(name);
    void action().finally(() => setBusyAction(null));
  };

  return (
    <>
      <div className="parley-inline-thread-card-header">
        <span className={`parley-thread-dot ${statusDotClass(thread)}`} />
        {thread.anchor.kind === "image_region" && (
          <ImageRegionThumb
            controller={controller}
            filePath={summary.file_path}
            anchor={thread.anchor}
          />
        )}
        <span className="parley-inline-thread-card-title">
          Thread ·{" "}
          {thread.anchor.kind === "file"
            ? shortFilePath(summary.file_path)
            : formatAnchorRange(thread.anchor)}
        </span>
        <AgentActivityBadge summary={summary} controller={controller} />
        {unhealthy && (
          <span
            className="parley-inline-anchor-warning"
            title={`Anchor ${thread.anchor.status}`}
          >
            <AlertTriangleIcon size={12} /> {thread.anchor.status}
          </span>
        )}
        <div className="parley-inline-thread-card-actions">
          {hasDrafts && (
            <SendTargetControl
              controller={controller}
              disabled={thread.pending_state === "pending_agent" || isDispatching}
              title="Send all drafts in this thread to the agent"
              onSend={(target) =>
                controller.sendThreadBatch(
                  thread.id,
                  target === "default" ? undefined : target,
                )
              }
            />
          )}
          <button
            type="button"
            className={`parley-icon-btn parley-card-tag-edit${editingTags ? " is-active" : ""}`}
            title="Add or edit tags"
            aria-label="Edit thread tags"
            aria-expanded={editingTags}
            disabled={busyAction !== null}
            onClick={() => setEditingTags((prev) => !prev)}
          >
            <TagIcon size={14} />
          </button>
          <button
            type="button"
            className="parley-icon-btn"
            title="Resolve thread"
            aria-label="Resolve thread"
            disabled={busyAction !== null}
            onClick={() =>
              runHeaderAction("resolve", () => controller.setResolved(filePath, threadId, true))
            }
          >
            <CheckIcon size={15} />
          </button>
          <button
            type="button"
            className="parley-icon-btn parley-icon-btn-danger"
            title="Delete thread"
            aria-label="Delete thread"
            disabled={busyAction !== null}
            onClick={() =>
              runHeaderAction("delete", () => controller.deleteThread(filePath, threadId))
            }
          >
            <TrashIcon size={15} />
          </button>
          <span className="parley-header-divider" aria-hidden="true" />
          <button
            type="button"
            className="parley-icon-btn parley-inline-thread-card-close"
            title="Close card"
            aria-label="Close thread card"
            onClick={() =>
              onCloseRequest !== undefined
                ? onCloseRequest()
                : controller.closeInlineThread(filePath)
            }
          >
            <CloseIcon size={15} />
          </button>
        </div>
      </div>
      <div className="parley-inline-thread-card-body">
        {!editingTags && (thread.tags ?? []).length > 0 && (
          <div className="parley-inline-card-tags">
            <ThreadTagsRow
              tags={thread.tags ?? []}
              onFilterTag={(tag) => controller.setTagFilter(tag)}
            />
          </div>
        )}
        {editingTags && (
          <div className="parley-inline-tag-editor">
            <ThreadTagEditor
              key={thread.id}
              initialTags={thread.tags ?? []}
              disabled={busyAction !== null}
              onSave={(tags) =>
                runHeaderAction("tags-save", async () => {
                  await controller.setThreadTags(thread.id, tags);
                  setEditingTags(false);
                })
              }
              onCancel={() => setEditingTags(false)}
            />
          </div>
        )}
        <ThreadCard summary={summary} isSelected={false} controller={controller} inline />
      </div>
    </>
  );
}
