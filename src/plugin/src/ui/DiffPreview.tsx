import { Fragment } from "react";
import type { ThreadSuggestion } from "../protocol";
import { compactDiffSpans, resolveInlineSuggestionSpans } from "./diffSpans";
import { CheckIcon, CloseIcon } from "./icons";

export interface DiffPreviewProps {
  readonly suggestion: ThreadSuggestion;
  readonly compact?: boolean;
  readonly disabled?: boolean;
  onAccept?: () => void;
  onReject?: () => void;
}

export function DiffPreview({
  suggestion,
  compact = false,
  disabled = false,
  onAccept,
  onReject,
}: DiffPreviewProps) {
  const resolved = resolveInlineSuggestionSpans(suggestion);
  const displaySpans = compact ? compactDiffSpans(resolved) : resolved;

  return (
    <div className={`parley-diff-preview${compact ? " is-compact" : ""}`}>
      <span className={`parley-diff-badge is-${suggestion.status}`}>{suggestion.status}</span>

      <div className="parley-diff-body">
        {displaySpans.map((span, index) => {
          const nextSpan = displaySpans[index + 1];
          const nextIsInsert =
            span.kind === "delete" &&
            nextSpan?.kind === "insert" &&
            (span.text.trim().length > 0 || nextSpan.text.trim().length > 0);
          const leadMatch =
            span.kind !== "equal" && span.text.trim().length > 0
              ? /^([\r\n]+)([\s\S]*)$/.exec(span.text)
              : null;
          const showPrefix = span.kind !== "equal" && span.text.trim().length > 0;
          const prefixLabel = span.kind === "delete" ? "- " : "+ ";

          return (
            <Fragment key={index}>
              {leadMatch ? (
                <>
                  {leadMatch[1]}
                  <span className={`parley-diff-span parley-diff-${span.kind}`}>
                    <span className="parley-diff-prefix" aria-hidden="true">
                      {prefixLabel}
                    </span>
                    {leadMatch[2]}
                  </span>
                </>
              ) : (
                <span className={`parley-diff-span parley-diff-${span.kind}`}>
                  {showPrefix && (
                    <span className="parley-diff-prefix" aria-hidden="true">
                      {prefixLabel}
                    </span>
                  )}
                  {span.text}
                </span>
              )}
              {nextIsInsert && (
                <span className="parley-diff-arrow" aria-hidden="true">
                  {" → "}
                </span>
              )}
            </Fragment>
          );
        })}
      </div>

      {suggestion.status === "pending" && (onAccept || onReject) && (
        <span className="parley-diff-actions">
          {onAccept && (
            <button
              type="button"
              className="parley-btn parley-btn-accept parley-icon-btn"
              title="Accept suggestion"
              aria-label="Accept suggestion"
              disabled={disabled}
              onClick={onAccept}
            >
              <CheckIcon size={14} />
            </button>
          )}
          {onReject && (
            <button
              type="button"
              className="parley-btn parley-btn-reject parley-icon-btn"
              title="Reject suggestion"
              aria-label="Reject suggestion"
              disabled={disabled}
              onClick={onReject}
            >
              <CloseIcon size={14} />
            </button>
          )}
        </span>
      )}
    </div>
  );
}
