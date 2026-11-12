import type { ThreadSuggestion } from "../protocol";
import { CheckIcon, CloseIcon } from "./icons";

export interface DiffPreviewProps {
  readonly suggestion: ThreadSuggestion;
  onAccept?: () => void;
  onReject?: () => void;
}

export function DiffPreview({ suggestion, onAccept, onReject }: DiffPreviewProps) {
  const spans = suggestion.diff_spans;

  return (
    <div className="parley-diff-preview">
      <span className={`parley-diff-badge is-${suggestion.status}`}>{suggestion.status}</span>

      {spans && spans.length > 0 ? (
        <span className="parley-diff-spans">
          {spans.map((span, index) => (
            <span key={index} className={`parley-diff-span parley-diff-${span.kind}`}>
              {span.text}
            </span>
          ))}
        </span>
      ) : (
        <span className="parley-diff-fallback">
          <span className="parley-diff-span parley-diff-delete">{suggestion.old_text}</span>
          <span className="parley-diff-arrow">→</span>
          <span className="parley-diff-span parley-diff-insert">{suggestion.replacement_text}</span>
        </span>
      )}

      {suggestion.status === "pending" && (onAccept || onReject) && (
        <span className="parley-diff-actions">
          {onAccept && (
            <button
              type="button"
              className="parley-btn parley-btn-accept parley-icon-btn"
              title="Accept suggestion"
              aria-label="Accept suggestion"
              onClick={onAccept}
            >
              <CheckIcon />
            </button>
          )}
          {onReject && (
            <button
              type="button"
              className="parley-btn parley-btn-reject parley-icon-btn"
              title="Reject suggestion"
              aria-label="Reject suggestion"
              onClick={onReject}
            >
              <CloseIcon />
            </button>
          )}
        </span>
      )}
    </div>
  );
}
