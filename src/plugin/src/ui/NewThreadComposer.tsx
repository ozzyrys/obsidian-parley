import { useEffect, useRef, useState, type KeyboardEvent } from "react";
import { CloseIcon, SaveIcon } from "./icons";

export interface NewThreadComposerProps {
  /** Quoted selection the new thread will anchor to; null for file-level threads. */
  readonly quote: string | null;
  /** Creates the thread with its first message. Controller methods never reject. */
  onSave(body: string): Promise<void> | void;
  onCancel(): void;
}

/**
 * Client-side composer shown before a thread exists. Comment triggers never
 * hit the daemon; the thread is created only when the user saves non-empty
 * text. Rendered in two hosts (sidebar and CM6 block widget) that both read
 * the same `pendingNewThread` store slice.
 */
export function NewThreadComposer({ quote, onSave, onCancel }: NewThreadComposerProps) {
  const [body, setBody] = useState("");
  const [busy, setBusy] = useState(false);
  const textareaRef = useRef<HTMLTextAreaElement>(null);

  // Grab focus immediately so the user can type without an extra click.
  useEffect(() => {
    textareaRef.current?.focus();
  }, []);

  const canSave = body.trim().length > 0 && !busy;

  const save = (): void => {
    if (!canSave) {
      return;
    }
    setBusy(true);
    // On success the parent clears pendingNewThread and this component
    // unmounts; the finally is a no-op then. On failure it re-enables Save
    // so the user can retry.
    void Promise.resolve(onSave(body))
      .catch(() => {
        // NIT-PLG-6: controller methods swallow their own errors and surface
        // Notices; this is a last-resort guard so an unexpected rejection can
        // never escape as an unhandled rejection.
      })
      .finally(() => setBusy(false));
  };

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.key === "Escape") {
      event.stopPropagation();
      onCancel();
    } else if (event.key === "Enter" && event.ctrlKey) {
      event.preventDefault();
      save();
    }
  };

  return (
    <div className="parley-new-thread-composer" onKeyDown={handleKeyDown}>
      {quote !== null && <blockquote className="parley-composer-quote">{quote}</blockquote>}
      <textarea
        ref={textareaRef}
        className="parley-textarea parley-composer-input"
        placeholder="Write the first message…"
        value={body}
        onChange={(event) => setBody(event.target.value)}
      />
      <div className="parley-composer-actions">
        <button type="button" className="parley-btn" disabled={!canSave} onClick={save}>
          <SaveIcon size={14} /> Save
        </button>
        <button type="button" className="parley-btn" disabled={busy} onClick={onCancel}>
          <CloseIcon size={14} /> Cancel
        </button>
      </div>
    </div>
  );
}
