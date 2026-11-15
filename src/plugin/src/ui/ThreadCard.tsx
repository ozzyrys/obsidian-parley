import { useEffect, useState } from "react";
import { useStore } from "zustand";
import type { CommentThread, ThreadSummaryDto } from "../protocol";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import { DiffPreview } from "./DiffPreview";
import { renderInlineMarkdown } from "./inlineMarkdown";
import { CheckIcon, CloseIcon, ReanchorIcon, ReopenIcon, SaveIcon, SendIcon, TrashIcon } from "./icons";

export interface ThreadCardProps {
  readonly summary: ThreadSummaryDto;
  readonly isSelected: boolean;
  readonly controller: ParleyThreadsController;
  /** Inline (in-document) variant: resolve/delete live in the card header. */
  readonly inline?: boolean;
}

export function statusDotClass(thread: CommentThread): string {
  if (thread.status === "resolved") {
    return "is-resolved";
  }
  if (thread.unread) {
    return "is-unread";
  }
  if (thread.pending_state === "pending_agent") {
    return "is-pending-agent";
  }
  if (thread.pending_state === "draft") {
    return "is-draft";
  }
  return "is-open";
}

function anchorPill(thread: CommentThread): string {
  const anchor = thread.anchor;
  if (anchor.kind === "markdown_text") {
    const range =
      anchor.end_line > anchor.start_line
        ? `L${anchor.start_line}–L${anchor.end_line}`
        : `L${anchor.start_line}`;
    if (anchor.status === "drifted" || anchor.status === "orphaned") {
      return `${range} ${anchor.status}`;
    }
    return range;
  }
  if (anchor.kind === "file") {
    return "file";
  }
  return anchor.kind;
}

export function ThreadCard({ summary, isSelected, controller, inline = false }: ThreadCardProps) {
  const thread = summary.thread;
  const [replyBody, setReplyBody] = useState("");
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [editingMessageId, setEditingMessageId] = useState<string | null>(null);
  const [editBody, setEditBody] = useState("");

  useEffect(() => {
    if (isSelected && thread.unread) {
      void controller.markThreadRead(summary.file_path, thread.id);
    }
  }, [isSelected, thread.unread, thread.id, summary.file_path, controller]);

  // Exit draft-edit mode when the edited message disappears or stops being a
  // draft (e.g. a 409 because another window dispatched the batch mid-edit).
  useEffect(() => {
    if (editingMessageId === null) {
      return;
    }
    const message = thread.messages.find((m) => m.id === editingMessageId);
    if (!message || message.delivery_state !== "draft") {
      setEditingMessageId(null);
      setEditBody("");
    }
  }, [editingMessageId, thread.messages]);

  const runAction = async (name: string, action: () => Promise<void>) => {
    setBusyAction(name);
    try {
      await action();
    } finally {
      setBusyAction(null);
    }
  };

  const handleReply = () => {
    const body = replyBody.trim();
    if (body.length === 0) {
      return;
    }
    void runAction("reply", async () => {
      await controller.replyToThread(summary.file_path, thread.id, body);
      setReplyBody("");
    });
  };

  const beginDraftEdit = (messageId: string, body: string) => {
    if (busyAction !== null) {
      return;
    }
    setEditingMessageId(messageId);
    setEditBody(body);
  };

  const cancelDraftEdit = () => {
    setEditingMessageId(null);
    setEditBody("");
  };

  const saveDraftEdit = (messageId: string) => {
    const body = editBody.trim();
    if (body.length === 0 || busyAction !== null) {
      return;
    }
    void runAction("draft-save", async () => {
      await controller.updateComment(summary.file_path, thread.id, messageId, body);
      setEditingMessageId(null);
      setEditBody("");
    });
  };

  const deleteDraftMessage = (messageId: string) => {
    void runAction("draft-delete", async () => {
      await controller.deleteComment(summary.file_path, thread.id, messageId);
    });
  };

  const hasDrafts = thread.messages.some((m) => m.delivery_state === "draft");
  // Shared in-flight dispatch guard (see store.dispatchingThreadIds): disables
  // the header Send while this thread's batch is queued or running.
  const isDispatching = useStore(
    controller.store,
    (s) => s.dispatchingThreadIds[thread.id] === true,
  );

  const suggestion = thread.suggestion;
  const needsReanchor =
    thread.anchor.kind === "markdown_text" &&
    (thread.anchor.status === "drifted" || thread.anchor.status === "orphaned");

  return (
    <div className={`parley-thread-card${isSelected ? " is-selected" : ""}`} data-thread-id={thread.id}>
      {/* The inline card sits directly below the anchored text: the line pill,
          quote and status dot all repeat context the reader already has — the
          shell header carries the dot instead. */}
      {!inline && (
        <div className="parley-thread-card-header">
          <span className={`parley-thread-dot ${statusDotClass(thread)}`} />
          <button
            type="button"
            className="parley-anchor-pill"
            onClick={() => void controller.jumpToThread(summary.file_path, thread)}
            title="Jump to anchor"
          >
            {anchorPill(thread)}
          </button>
          {thread.anchor.kind === "markdown_text" && (
            <button
              type="button"
              className="parley-thread-quote"
              onClick={() => void controller.jumpToThread(summary.file_path, thread)}
              title="Quote snippet"
            >
              “{thread.anchor.exact.slice(0, 48)}”
            </button>
          )}
          {hasDrafts && (
            <button
              type="button"
              className="parley-btn parley-icon-btn"
              title="Send all drafts in this thread to the agent"
              aria-label="Send thread to agent"
              disabled={busyAction !== null || isDispatching}
              onClick={() => void runAction("send-batch", () => controller.sendThreadBatch(thread.id))}
            >
              <SendIcon />
            </button>
          )}
        </div>
      )}

      <ul className="parley-thread-messages">
        {thread.messages.map((message) => {
          const isDraft = message.delivery_state === "draft";
          const isEditing = isDraft && editingMessageId === message.id;
          return (
            <li key={message.id} className={`parley-message is-${message.role}${isDraft ? " is-draft" : ""}`}>
              <span className="parley-message-author">{message.author_name}</span>
              {isEditing ? (
                <div className="parley-draft-edit">
                  <textarea
                    className="parley-textarea parley-draft-edit-input"
                    value={editBody}
                    autoFocus
                    onChange={(event) => setEditBody(event.target.value)}
                    onKeyDown={(event) => {
                      if (event.key === "Enter" && event.ctrlKey) {
                        event.preventDefault();
                        saveDraftEdit(message.id);
                      } else if (event.key === "Escape") {
                        event.preventDefault();
                        cancelDraftEdit();
                      }
                    }}
                  />
                  <div className="parley-draft-edit-actions">
                    <button
                      type="button"
                      className="parley-btn parley-icon-btn"
                      title="Save draft"
                      aria-label="Save draft"
                      disabled={busyAction !== null || editBody.trim().length === 0}
                      onClick={() => saveDraftEdit(message.id)}
                    >
                      <CheckIcon />
                    </button>
                    <button
                      type="button"
                      className="parley-btn parley-icon-btn"
                      title="Cancel editing"
                      aria-label="Cancel editing"
                      disabled={busyAction !== null}
                      onClick={cancelDraftEdit}
                    >
                      <CloseIcon />
                    </button>
                  </div>
                </div>
              ) : isDraft ? (
                <span
                  className="parley-message-body parley-draft-bubble"
                  role="button"
                  tabIndex={0}
                  title="Click to edit this draft"
                  onClick={() => beginDraftEdit(message.id, message.body)}
                  onKeyDown={(event) => {
                    if (event.key === "Enter") {
                      event.preventDefault();
                      beginDraftEdit(message.id, message.body);
                    }
                  }}
                >
                  {/* Output of renderInlineMarkdown is escape-first: only its own tags can appear. */}
                  <span dangerouslySetInnerHTML={{ __html: renderInlineMarkdown(message.body) }} />
                  <button
                    type="button"
                    className="parley-btn parley-icon-btn parley-draft-delete"
                    title="Delete draft"
                    aria-label="Delete draft"
                    disabled={busyAction !== null}
                    onClick={(event) => {
                      event.stopPropagation();
                      deleteDraftMessage(message.id);
                    }}
                  >
                    <CloseIcon size={12} />
                  </button>
                </span>
              ) : (
                /* Output of renderInlineMarkdown is escape-first: only its own tags can appear. */
                <span
                  className="parley-message-body"
                  dangerouslySetInnerHTML={{ __html: renderInlineMarkdown(message.body) }}
                />
              )}
            </li>
          );
        })}
      </ul>

      {suggestion && (
        <DiffPreview
          suggestion={suggestion}
          onAccept={() => void runAction("accept", () => controller.acceptSuggestion(summary.file_path, thread))}
          onReject={() => void runAction("reject", () => controller.rejectSuggestion(summary.file_path, thread))}
        />
      )}

      <div className="parley-thread-reply">
        <textarea
          className="parley-textarea"
          placeholder="Reply to this thread..."
          value={replyBody}
          onChange={(event) => setReplyBody(event.target.value)}
        />
        <div className="parley-thread-reply-actions">
          <button
            type="button"
            className="parley-btn parley-icon-btn"
            title="Add draft"
            aria-label="Add draft"
            disabled={busyAction !== null || replyBody.trim().length === 0}
            onClick={handleReply}
          >
            <SaveIcon />
          </button>
        </div>
      </div>

      {(needsReanchor || !inline) && (
        <div className="parley-thread-card-actions">
          {!inline && (
            <button
              type="button"
              className="parley-btn parley-icon-btn"
              title={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
              aria-label={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
              disabled={busyAction !== null}
              onClick={() =>
                void runAction("resolve", () =>
                  controller.setResolved(summary.file_path, thread.id, thread.status !== "resolved"),
                )
              }
            >
              {thread.status === "resolved" ? <ReopenIcon /> : <CheckIcon />}
            </button>
          )}
          {needsReanchor && (
            <button
              type="button"
              className="parley-btn parley-icon-btn"
              title="Re-anchor to selection"
              aria-label="Re-anchor to selection"
              disabled={busyAction !== null}
              onClick={() => void runAction("reanchor", () => controller.reanchorToSelection(summary.file_path, thread.id))}
            >
              <ReanchorIcon />
            </button>
          )}
          {!inline && (
            <button
              type="button"
              className="parley-btn parley-btn-danger parley-icon-btn"
              title="Delete thread"
              aria-label="Delete thread"
              disabled={busyAction !== null}
              onClick={() => void runAction("delete", () => controller.deleteThread(summary.file_path, thread.id))}
            >
              <TrashIcon />
            </button>
          )}
        </div>
      )}
    </div>
  );
}
