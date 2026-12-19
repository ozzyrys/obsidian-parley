import { useEffect, useState, type MouseEvent } from "react";
import { useStore } from "zustand";
import type { CommentThread, ThreadSummaryDto } from "../protocol";
import { agentActivityState } from "./agentActivity";
import { formatAnchorRange, isAnchorUnhealthy, shortFilePath } from "./anchorLabel";
import { ImageRegionThumb } from "./ImageRegionThumb";
import { formatMessageTimestamp } from "./formatTimestamp";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import { DiffPreview } from "./DiffPreview";
import { renderInlineMarkdown } from "./inlineMarkdown";
import { SendTargetControl } from "./SendTargetControl";
import { normalizeTags } from "../tags";
import {
  AlertTriangleIcon,
  CheckIcon,
  CloseIcon,
  EditIcon,
  ReanchorIcon,
  ReopenIcon,
  SaveIcon,
  SendIcon,
  TagIcon,
  TrashIcon,
} from "./icons";

export interface ThreadCardProps {
  readonly summary: ThreadSummaryDto;
  readonly isSelected: boolean;
  readonly controller: ParleyThreadsController;
  /** Inline (in-document) variant: resolve/delete live in the card header. */
  readonly inline?: boolean;
}

/** Click delegation for `vault:` links inside rendered message bodies; other links keep native behavior. */
function handleVaultLinkClick(
  event: MouseEvent<HTMLElement>,
  controller: ParleyThreadsController,
): void {
  const anchor = (event.target as HTMLElement | null)?.closest?.("a[data-vault-path]");
  if (!anchor) {
    return;
  }
  event.preventDefault();
  event.stopPropagation();
  controller.openVaultPath(anchor.getAttribute("data-vault-path") ?? "");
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

function quoteLabel(thread: CommentThread, filePath: string): string {
  if (thread.anchor.kind === "markdown_text") {
    return `“${thread.anchor.exact}”`;
  }
  if (thread.anchor.kind === "file" || thread.anchor.kind === "image_region") {
    // Image-region threads are anchored to the image file itself; the label
    // is its path (the region rect is conveyed by the card thumbnail).
    return shortFilePath(filePath);
  }
  return thread.anchor.kind;
}

/**
 * "agent is working…" liveness badge for pending_agent threads. Derived from
 * the target PTY session's last-output timestamp (see agentActivity.ts);
 * renders nothing when the thread is not pending or has no PTY target.
 * Re-renders on every session poll (new session object ⇒ new selector
 * result), so working→stale transitions surface within one poll interval.
 */
export function AgentActivityBadge({
  summary,
  controller,
}: {
  readonly summary: ThreadSummaryDto;
  readonly controller: ParleyThreadsController;
}) {
  const sessionId = summary.target_pty_session_id;
  const session = useStore(
    controller.store,
    (s) => (sessionId === null ? undefined : s.ptySessions.find((p) => p.session_id === sessionId)),
  );
  const activity = agentActivityState(summary.thread.pending_state, sessionId, session);
  if (activity === null) {
    return null;
  }
  const working = activity === "working";
  return (
    <span
      className={`parley-agent-activity${working ? " is-working" : " is-stale"}`}
      title={
        working
          ? "The agent's terminal has produced output recently (rough estimate)"
          : "No recent output from the agent's terminal (rough estimate)"
      }
    >
      <span className="parley-agent-activity-dot" aria-hidden="true" />
      <span className="parley-agent-activity-label">
        {working ? "agent is working…" : "no recent activity"}
      </span>
    </span>
  );
}

export interface ThreadTagEditorProps {
  readonly initialTags: readonly string[];
  readonly disabled?: boolean;
  onSave(tags: readonly string[]): void;
  onCancel(): void;
}

export function ThreadTagEditor({
  initialTags,
  disabled = false,
  onSave,
  onCancel,
}: ThreadTagEditorProps) {
  const [draftTags, setDraftTags] = useState<string[]>(() => [...initialTags]);
  const [draftTagInput, setDraftTagInput] = useState("");

  const commitDraftInput = (): string[] => {
    const v = draftTagInput.trim();
    if (!v) return draftTags;
    const next = normalizeTags([...draftTags, v]);
    setDraftTags(next);
    setDraftTagInput("");
    return next;
  };

  return (
    <div className="parley-tag-editor" onClick={(e) => e.stopPropagation()}>
      <div className="parley-tag-editor-box">
        {draftTags.map((tag) => (
          <span key={tag} className="parley-tag-chip">
            <span className="parley-tag-chip-hash" aria-hidden="true">#</span>
            <span className="parley-tag-chip-label">{tag}</span>
            <button
              type="button"
              className="parley-tag-chip-x"
              aria-label={`Remove tag ${tag}`}
              disabled={disabled}
              onClick={() => setDraftTags((prev) => prev.filter((t) => t !== tag))}
            >
              <CloseIcon size={10} />
            </button>
          </span>
        ))}
        <input
          type="text"
          autoFocus
          disabled={disabled}
          className="parley-tag-editor-input"
          placeholder={draftTags.length === 0 ? "Add tag… (Enter)" : "Add tag…"}
          value={draftTagInput}
          onChange={(e) => setDraftTagInput(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Enter" || e.key === ",") {
              e.preventDefault();
              e.stopPropagation();
              commitDraftInput();
            } else if (e.key === "Backspace" && draftTagInput.length === 0 && draftTags.length > 0) {
              e.preventDefault();
              e.stopPropagation();
              setDraftTags((prev) => prev.slice(0, -1));
            } else if (e.key === "Escape") {
              e.preventDefault();
              e.stopPropagation();
              onCancel();
            }
          }}
        />
      </div>
      <div className="parley-tag-editor-actions">
        <button
          type="button"
          className="parley-btn"
          disabled={disabled}
          onClick={() => onSave(commitDraftInput())}
        >
          Save
        </button>
        <button
          type="button"
          className="parley-btn"
          disabled={disabled}
          onClick={onCancel}
        >
          Cancel
        </button>
      </div>
    </div>
  );
}

export function ThreadTagsRow({
  tags,
  onFilterTag,
}: {
  readonly tags: readonly string[];
  onFilterTag(tag: string): void;
}) {
  if (tags.length === 0) return null;
  return (
    <div className="parley-card-tags">
      {tags.map((tag) => (
        <button
          key={tag}
          type="button"
          className="parley-card-tag-chip"
          title={`Filter by tag #${tag}`}
          onClick={(event) => {
            event.stopPropagation();
            onFilterTag(tag);
          }}
        >
          <span className="parley-tag-chip-hash" aria-hidden="true">#</span>
          {tag}
        </button>
      ))}
    </div>
  );
}

export function ThreadCard({ summary, isSelected, controller, inline = false }: ThreadCardProps) {
  const thread = summary.thread;
  const [replyBody, setReplyBody] = useState("");
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [editingMessageId, setEditingMessageId] = useState<string | null>(null);
  const [editBody, setEditBody] = useState("");
  const [editingTags, setEditingTags] = useState(false);

  const isExpanded = inline || isSelected;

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

  const saveReplyDraft = (): Promise<void> => {
    const body = replyBody.trim();
    if (body.length === 0) {
      return Promise.resolve();
    }
    return runAction("reply", async () => {
      await controller.replyToThread(summary.file_path, thread.id, body);
      setReplyBody("");
    });
  };

  const handleReply = () => {
    void saveReplyDraft();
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
  const needsReanchor = isAnchorUnhealthy(thread.anchor);
  const firstDraft = hasDrafts
    ? thread.messages.find((m) => m.delivery_state === "draft")
    : undefined;
  const latestMessage =
    thread.messages.length > 0 ? thread.messages[thread.messages.length - 1] : undefined;

  const toggleSidebarSelection = () => {
    if (inline) {
      return;
    }
    const expanding = !isSelected;
    controller.store.getState().setSelectedThread(isSelected ? null : thread.id);
    // Auto-sync (sidebar header toggle): expanding a card opens its file and
    // scrolls to the thread, same behaviour as clicking the line-number pill.
    if (expanding && controller.store.getState().autosyncOpenThreads) {
      void controller.jumpToThread(summary.file_path, thread);
    }
  };

  const handleCardClick = (event: MouseEvent<HTMLDivElement>) => {
    if (inline || isSelected) {
      return;
    }
    // Ignore clicks on nested interactive controls (tag chips, edit/re-anchor
    // buttons, diff actions) so they don't also expand/jump the card.
    const target = event.target as HTMLElement | null;
    if (target?.closest?.("button, input, textarea, select, a")) {
      return;
    }
    controller.store.getState().setSelectedThread(thread.id);
    if (controller.store.getState().autosyncOpenThreads) {
      void controller.jumpToThread(summary.file_path, thread);
    }
  };

  const stopIfButton = (event: MouseEvent<HTMLDivElement>) => {
    const target = event.target as HTMLElement | null;
    if (target?.closest?.("button")) {
      event.stopPropagation();
    }
  };

  return (
    <div
      className={`parley-thread-card${isSelected ? " is-selected" : ""}${!inline && !isSelected ? " is-collapsed" : ""}`}
      data-thread-id={thread.id}
      onClick={handleCardClick}
    >
      {/* Sidebar card header: single-line quote-first row with a dedicated
          toggle button and sibling action buttons (no nested interactive controls). */}
      {!inline && (
        <>
        <div className="parley-thread-card-header">
          <button
            type="button"
            className="parley-thread-header-toggle"
            aria-expanded={isSelected}
            onClick={(event) => {
              event.stopPropagation();
              toggleSidebarSelection();
            }}
          >
            <span className={`parley-thread-dot ${statusDotClass(thread)}`} />
            {thread.anchor.kind === "image_region" && (
              <ImageRegionThumb
                controller={controller}
                filePath={summary.file_path}
                anchor={thread.anchor}
              />
            )}
            <span
              className="parley-thread-quote"
              title={
                thread.anchor.kind === "file" || thread.anchor.kind === "image_region"
                  ? summary.file_path
                  : quoteLabel(thread, summary.file_path)
              }
            >
              {quoteLabel(thread, summary.file_path)}
            </span>
          </button>
          <button
            type="button"
            className={`parley-anchor-ref${needsReanchor ? " is-unhealthy" : ""}`}
            onClick={(event) => {
              event.stopPropagation();
              void controller.jumpToThread(summary.file_path, thread);
            }}
            title="Jump to anchor"
          >
            {needsReanchor && <AlertTriangleIcon size={12} />}
            <span>{formatAnchorRange(thread.anchor)}</span>
          </button>
          <button
            type="button"
            className={`parley-icon-btn parley-card-tag-edit${editingTags ? " is-active" : ""}`}
            title="Add or edit tags"
            aria-label="Edit thread tags"
            aria-expanded={editingTags}
            onClick={(event) => {
              event.stopPropagation();
              setEditingTags((prev) => !prev);
            }}
          >
            <TagIcon size={13} />
          </button>
          {thread.pending_state === "pending_agent" && (
            <>
              <AgentActivityBadge summary={summary} controller={controller} />
              <button
                type="button"
                className="parley-btn parley-pending-action-btn"
                title="Move this thread back to draft (pull it out of the pending batch)"
                aria-label="Unsend thread"
                disabled={busyAction !== null || isDispatching}
                onClick={(event) => {
                  event.stopPropagation();
                  void runAction("unsend", () => controller.unsendThread(thread.id));
                }}
              >
                Unsend
              </button>
              <button
                type="button"
                className="parley-btn parley-pending-action-btn"
                title="Unsend and re-dispatch to the batch's original terminal"
                aria-label="Resend thread"
                disabled={busyAction !== null || isDispatching}
                onClick={(event) => {
                  event.stopPropagation();
                  void runAction("resend", () => controller.resendThread(thread.id));
                }}
              >
                Resend
              </button>
            </>
          )}
          {hasDrafts && (
            <button
              type="button"
              className="parley-icon-btn parley-send-btn mod-cta"
              title="Send all drafts in this thread to the agent"
              aria-label="Send thread to agent"
              disabled={busyAction !== null || isDispatching}
              onClick={(event) => {
                event.stopPropagation();
                void runAction("send-batch", () => controller.sendThreadBatch(thread.id));
              }}
            >
              <SendIcon size={13} />
            </button>
          )}
          {isSelected && (
            <>
              <button
                type="button"
                className="parley-icon-btn"
                title={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
                aria-label={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
                disabled={busyAction !== null}
                onClick={(event) => {
                  event.stopPropagation();
                  void runAction("resolve", () =>
                    controller.setResolved(summary.file_path, thread.id, thread.status !== "resolved"),
                  );
                }}
              >
                {thread.status === "resolved" ? <ReopenIcon size={14} /> : <CheckIcon size={14} />}
              </button>
              <button
                type="button"
                className="parley-icon-btn parley-icon-btn-danger"
                title="Delete thread"
                aria-label="Delete thread"
                disabled={busyAction !== null}
                onClick={(event) => {
                  event.stopPropagation();
                  void runAction("delete", () => controller.deleteThread(summary.file_path, thread.id));
                }}
              >
                <TrashIcon size={14} />
              </button>
            </>
          )}
        </div>
        <ThreadTagsRow
          tags={thread.tags ?? []}
          onFilterTag={(tag) => controller.setTagFilter(tag)}
        />
        </>
      )}
      {!inline && editingTags && (
        <ThreadTagEditor
          key={thread.id}
          initialTags={thread.tags ?? []}
          disabled={busyAction !== null}
          onSave={(tags) => {
            void runAction("tags-save", async () => {
              await controller.setThreadTags(thread.id, tags);
              setEditingTags(false);
            });
          }}
          onCancel={() => setEditingTags(false)}
        />
      )}

      {/* Collapsed sidebar preview: one contextual strip below the single-line header. */}
      {!isExpanded && (
        <div className="parley-thread-collapsed-preview">
          {suggestion?.status === "pending" ? (
            <div onClick={stopIfButton}>
              <DiffPreview
                compact
                suggestion={suggestion}
                disabled={busyAction !== null}
                onAccept={() => void runAction("accept", () => controller.acceptSuggestion(summary.file_path, thread))}
                onReject={() => void runAction("reject", () => controller.rejectSuggestion(summary.file_path, thread))}
              />
            </div>
          ) : needsReanchor ? (
            <div className="parley-drifted-row">
              <span className="parley-drifted-label">Anchor {thread.anchor.status}</span>
              <button
                type="button"
                className="parley-btn parley-reanchor-btn"
                title="Re-anchor to selection"
                aria-label="Re-anchor to selection"
                disabled={busyAction !== null}
                onClick={(event) => {
                  event.stopPropagation();
                  void runAction("reanchor", () => controller.reanchorToSelection(summary.file_path, thread.id));
                }}
              >
                <ReanchorIcon size={13} /> Re-anchor
              </button>
              <div className="parley-drifted-actions">
                <button
                  type="button"
                  className="parley-icon-btn"
                  title={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
                  aria-label={thread.status === "resolved" ? "Reopen thread" : "Resolve thread"}
                  disabled={busyAction !== null}
                  onClick={(event) => {
                    event.stopPropagation();
                    void runAction("resolve", () =>
                      controller.setResolved(summary.file_path, thread.id, thread.status !== "resolved"),
                    );
                  }}
                >
                  {thread.status === "resolved" ? <ReopenIcon size={14} /> : <CheckIcon size={14} />}
                </button>
                <button
                  type="button"
                  className="parley-icon-btn parley-icon-btn-danger"
                  title="Delete thread"
                  aria-label="Delete thread"
                  disabled={busyAction !== null}
                  onClick={(event) => {
                    event.stopPropagation();
                    void runAction("delete", () => controller.deleteThread(summary.file_path, thread.id));
                  }}
                >
                  <TrashIcon size={14} />
                </button>
              </div>
            </div>
          ) : firstDraft ? (
            <div className="parley-draft-preview-chip">
              <span className="parley-draft-badge">Draft</span>
              <span className="parley-draft-preview-text">
                {firstDraft.author_name}: {firstDraft.body}
              </span>
            </div>
          ) : latestMessage ? (
            <div className="parley-message-preview">
              {latestMessage.author_name}: {latestMessage.body}
            </div>
          ) : null}
        </div>
      )}

      {/* Full thread view: rendered for the inline card OR focused sidebar card. */}
      {isExpanded && (
        <>
          <ul className="parley-thread-messages">
            {thread.messages.map((message) => {
              const isDraft = message.delivery_state === "draft";
              const isEditing = isDraft && editingMessageId === message.id;
              const formattedTime = formatMessageTimestamp(message.created_at);
              return (
                <li
                  key={message.id}
                  className={`parley-message is-${message.role}${isDraft ? " is-draft" : ""}`}
                >
                  {isEditing ? (
                    <>
                      <div className="parley-message-header">
                        <span className="parley-draft-badge">Draft</span>
                        <span className="parley-message-author">{message.author_name}</span>
                      </div>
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
                            className="parley-icon-btn"
                            title="Save draft"
                            aria-label="Save draft"
                            disabled={busyAction !== null || editBody.trim().length === 0}
                            onClick={() => saveDraftEdit(message.id)}
                          >
                            <CheckIcon size={14} />
                          </button>
                          <button
                            type="button"
                            className="parley-icon-btn"
                            title="Cancel editing"
                            aria-label="Cancel editing"
                            disabled={busyAction !== null}
                            onClick={cancelDraftEdit}
                          >
                            <CloseIcon size={14} />
                          </button>
                        </div>
                      </div>
                    </>
                  ) : isDraft ? (
                    <div className="parley-draft-bubble">
                      <div className="parley-draft-bubble-header">
                        <span className="parley-draft-badge">Draft</span>
                        <span className="parley-message-author">{message.author_name}</span>
                        <div className="parley-draft-bubble-actions">
                          <button
                            type="button"
                            className="parley-icon-btn"
                            title="Edit draft"
                            aria-label="Edit draft"
                            disabled={busyAction !== null}
                            onClick={(event) => {
                              event.stopPropagation();
                              beginDraftEdit(message.id, message.body);
                            }}
                          >
                            <EditIcon size={13} />
                          </button>
                          <button
                            type="button"
                            className="parley-icon-btn parley-icon-btn-danger"
                            title="Delete draft"
                            aria-label="Delete draft"
                            disabled={busyAction !== null}
                            onClick={(event) => {
                              event.stopPropagation();
                              deleteDraftMessage(message.id);
                            }}
                          >
                            <CloseIcon size={13} />
                          </button>
                        </div>
                      </div>
                      <div
                        className="parley-draft-body-trigger"
                        role="button"
                        tabIndex={0}
                        title="Click to edit this draft"
                        onClick={() => beginDraftEdit(message.id, message.body)}
                        onKeyDown={(event) => {
                          if (event.key === "Enter" || event.key === " ") {
                            event.preventDefault();
                            beginDraftEdit(message.id, message.body);
                          }
                        }}
                      >
                        {/* Output of renderInlineMarkdown is escape-first: only its own tags can appear. */}
                        <span
                          className="parley-message-body"
                          onClick={(event) => handleVaultLinkClick(event, controller)}
                          dangerouslySetInnerHTML={{ __html: renderInlineMarkdown(message.body) }}
                        />
                      </div>
                    </div>
                  ) : (
                    <>
                      <div className="parley-message-header">
                        <span className="parley-message-author">{message.author_name}</span>
                        {formattedTime.length > 0 && (
                          <time
                            className="parley-message-time"
                            dateTime={message.created_at}
                            title={message.created_at}
                          >
                            {formattedTime}
                          </time>
                        )}
                      </div>
                      {/* Output of renderInlineMarkdown is escape-first: only its own tags can appear. */}
                      <span
                        className="parley-message-body"
                        onClick={(event) => handleVaultLinkClick(event, controller)}
                        dangerouslySetInnerHTML={{ __html: renderInlineMarkdown(message.body) }}
                      />
                    </>
                  )}
                </li>
              );
            })}
          </ul>

          {suggestion && (
            <DiffPreview
              suggestion={suggestion}
              disabled={busyAction !== null}
              onAccept={() => void runAction("accept", () => controller.acceptSuggestion(summary.file_path, thread))}
              onReject={() => void runAction("reject", () => controller.rejectSuggestion(summary.file_path, thread))}
            />
          )}

          {needsReanchor && (
            <div className="parley-drifted-row">
              <span className="parley-drifted-label">Anchor {thread.anchor.status}</span>
              <button
                type="button"
                className="parley-btn parley-reanchor-btn"
                title="Re-anchor to selection"
                aria-label="Re-anchor to selection"
                disabled={busyAction !== null}
                onClick={() => void runAction("reanchor", () => controller.reanchorToSelection(summary.file_path, thread.id))}
              >
                <ReanchorIcon size={13} /> Re-anchor
              </button>
            </div>
          )}

          <div className="parley-thread-reply">
            <textarea
              className="parley-textarea"
              placeholder="Reply to this thread..."
              value={replyBody}
              onChange={(event) => setReplyBody(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === "Enter" && event.ctrlKey) {
                  event.preventDefault();
                  handleReply();
                }
              }}
            />
            <div className="parley-thread-reply-actions">
              <SendTargetControl
                controller={controller}
                disabled={
                  busyAction !== null ||
                  (replyBody.trim().length === 0 &&
                    !thread.messages.some((m) => m.delivery_state === "draft"))
                }
                title="Send all drafts in this thread to the agent"
                onSend={async (target) => {
                  await saveReplyDraft();
                  await controller.sendThreadBatch(
                    thread.id,
                    target === "default" ? undefined : target,
                  );
                }}
                saveSlot={
                  <button
                    type="button"
                    className="parley-send-group-btn parley-save-draft-btn"
                    title="Save reply (Ctrl+Enter)"
                    aria-label="Save"
                    disabled={busyAction !== null || replyBody.trim().length === 0}
                    onClick={() => void saveReplyDraft()}
                  >
                    <SaveIcon size={13} /> Save
                  </button>
                }
              />
            </div>
          </div>
        </>
      )}
    </div>
  );
}
