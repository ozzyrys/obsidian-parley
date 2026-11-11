import { useEffect, useState } from "react";
import type { CommentThread, ThreadSummaryDto } from "../protocol";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import { DiffPreview } from "./DiffPreview";

export interface ThreadCardProps {
  readonly summary: ThreadSummaryDto;
  readonly isSelected: boolean;
  readonly controller: ParleyThreadsController;
}

function statusDotClass(thread: CommentThread): string {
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

export function ThreadCard({ summary, isSelected, controller }: ThreadCardProps) {
  const thread = summary.thread;
  const [replyBody, setReplyBody] = useState("");
  const [busyAction, setBusyAction] = useState<string | null>(null);

  useEffect(() => {
    if (isSelected && thread.unread) {
      void controller.markThreadRead(summary.file_path, thread.id);
    }
  }, [isSelected, thread.unread, thread.id, summary.file_path, controller]);

  const runAction = async (name: string, action: () => Promise<void>) => {
    setBusyAction(name);
    try {
      await action();
    } finally {
      setBusyAction(null);
    }
  };

  const handleReply = (sendNow: boolean) => {
    const body = replyBody.trim();
    if (body.length === 0) {
      return;
    }
    void runAction("reply", async () => {
      await controller.replyToThread(summary.file_path, thread.id, body, sendNow);
      setReplyBody("");
    });
  };

  const suggestion = thread.suggestion;
  const needsReanchor =
    thread.anchor.kind === "markdown_text" &&
    (thread.anchor.status === "drifted" || thread.anchor.status === "orphaned");

  return (
    <div className={`parley-thread-card${isSelected ? " is-selected" : ""}`}>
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
      </div>

      <ul className="parley-thread-messages">
        {thread.messages.map((message) => (
          <li key={message.id} className={`parley-message is-${message.role}`}>
            <span className="parley-message-author">{message.author_name}</span>
            <span className="parley-message-body">{message.body}</span>
          </li>
        ))}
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
            className="parley-btn"
            disabled={busyAction !== null || replyBody.trim().length === 0}
            onClick={() => handleReply(false)}
          >
            Add Draft
          </button>
          <button
            type="button"
            className="parley-btn"
            disabled={busyAction !== null || replyBody.trim().length === 0}
            onClick={() => handleReply(true)}
          >
            Send Now
          </button>
        </div>
      </div>

      <div className="parley-thread-card-actions">
        <button
          type="button"
          className="parley-btn"
          disabled={busyAction !== null}
          onClick={() =>
            void runAction("resolve", () =>
              controller.setResolved(summary.file_path, thread.id, thread.status !== "resolved"),
            )
          }
        >
          {thread.status === "resolved" ? "Reopen" : "Resolve"}
        </button>
        {needsReanchor && (
          <button
            type="button"
            className="parley-btn"
            disabled={busyAction !== null}
            onClick={() => void runAction("reanchor", () => controller.reanchorToSelection(summary.file_path, thread.id))}
          >
            Re-anchor
          </button>
        )}
        <button
          type="button"
          className="parley-btn parley-btn-danger"
          disabled={busyAction !== null}
          onClick={() => void runAction("delete", () => controller.deleteThread(summary.file_path, thread.id))}
        >
          Delete
        </button>
      </div>
    </div>
  );
}
