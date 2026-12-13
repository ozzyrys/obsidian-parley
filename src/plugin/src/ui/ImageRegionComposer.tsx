import { useEffect, useRef, useState, type KeyboardEvent } from "react";
import type { SendTargetSelection } from "./SendTargetControl";
import { SendTargetControl } from "./SendTargetControl";
import type { ParleyThreadsController } from "./ThreadsSidebar";
import { CloseIcon, SaveIcon } from "./icons";

interface ImageRegionComposerProps {
  readonly controller: ParleyThreadsController;
  /** Clears the pending image-region thread (Escape / Cancel). */
  readonly onCancel: () => void;
}

/**
 * Floating composer for image-region threads: the same textarea + Save/Send +
 * target-select pattern as the inline thread composer (NewThreadComposer /
 * ThreadCard reply), rendered over the image at the selected region. Save
 * creates a draft thread; Send creates it and dispatches to the picked
 * target (default agent first, matching the sidebar convention).
 */
export function ImageRegionComposer({ controller, onCancel }: ImageRegionComposerProps) {
  const [body, setBody] = useState("");
  const [busy, setBusy] = useState(false);
  const textareaRef = useRef<HTMLTextAreaElement>(null);

  // Grab focus immediately so the user can type without an extra click.
  useEffect(() => {
    textareaRef.current?.focus();
  }, []);

  const canSubmit = body.trim().length > 0 && !busy;

  const save = (): void => {
    if (!canSubmit) {
      return;
    }
    setBusy(true);
    // On success the parent clears pendingNewThread and this component
    // unmounts; on failure the pending state survives for a retry.
    void controller
      .savePendingNewThread(body)
      .catch(() => {
        // Controller methods surface their own Notices; last-resort guard so
        // an unexpected rejection can never escape (NIT-PLG-6 pattern).
      })
      .finally(() => setBusy(false));
  };

  const send = async (target: SendTargetSelection): Promise<void> => {
    if (!canSubmit) {
      return;
    }
    setBusy(true);
    try {
      await controller.sendPendingNewThread(
        body,
        target === "default" ? undefined : target,
      );
    } finally {
      setBusy(false);
    }
  };

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.key === "Escape") {
      if (busy) {
        // Save/send in flight: same guard the Cancel button uses. Clearing
        // pending state mid-flight would still let the thread be created.
        return;
      }
      event.stopPropagation();
      onCancel();
    } else if (event.key === "Enter" && event.ctrlKey) {
      event.preventDefault();
      save();
    }
  };

  return (
    <div className="parley-new-thread-composer parley-image-region-composer" onKeyDown={handleKeyDown}>
      <textarea
        ref={textareaRef}
        className="parley-textarea parley-composer-input"
        placeholder="Comment on this image region…"
        value={body}
        onChange={(event) => setBody(event.target.value)}
      />
      <div className="parley-composer-actions">
        <SendTargetControl
          controller={controller}
          disabled={!canSubmit}
          title="Create thread and send to agent"
          onSend={send}
          saveSlot={
            <button
              type="button"
              className="parley-send-group-btn parley-save-draft-btn"
              title="Save as draft thread (Ctrl+Enter)"
              aria-label="Save"
              disabled={!canSubmit}
              onClick={save}
            >
              <SaveIcon size={13} /> Save
            </button>
          }
        />
        <button type="button" className="parley-btn" disabled={busy} onClick={onCancel}>
          <CloseIcon size={14} /> Cancel
        </button>
      </div>
    </div>
  );
}