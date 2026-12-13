import type {
  CommentThread,
  MarkdownTextAnchor,
  SuggestionDecisionRequestDto,
  ThreadSummaryDto,
} from "../protocol";
import {
  findAllHorizontalWhitespaceOccurrences,
  horizontalWhitespaceEndsWith,
  horizontalWhitespaceEquals,
  horizontalWhitespaceStartsWith,
} from "../ui/diffSpans";

/**
 * Minimal editor adapter so the accept protocol is unit-testable without
 * Obsidian. Backed in production by `EditorView.state.doc.toString()` and
 * `EditorView.dispatch({ changes: { from, to, insert } })`, which keeps the
 * replacement inside native CM6 undo history.
 */
export interface OpenEditorHandle {
  getDocText(): string;
  replaceRange(from: number, to: number, insertText: string): void;
}

/** Structural seam over `ParleyDaemonClient.decideSuggestion`. */
export interface SuggestionDecisionClient {
  decideSuggestion(
    vaultId: string,
    threadId: string,
    suggestionId: string,
    payload: SuggestionDecisionRequestDto,
  ): Promise<ThreadSummaryDto>;
}

export class SuggestionConflictError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "SuggestionConflictError";
  }
}

interface ResolvedSpan {
  readonly from: number;
  readonly to: number;
}

/** Mirrors the daemon's MarkdownAnchorEngine.ContextRadiusChars. */
const ANCHOR_CONTEXT_RADIUS = 200;

/**
 * True when the document text surrounding `candidate` agrees with the anchor's
 * recorded prefix/suffix context. Empty anchor context matches trivially (the
 * anchor sat at a document boundary).
 */
function anchorContextMatches(
  docText: string,
  from: number,
  to: number,
  anchor: MarkdownTextAnchor,
  ignoreHorizontalWhitespace: boolean,
): boolean {
  const docPrefix = docText.slice(Math.max(0, from - ANCHOR_CONTEXT_RADIUS), from);
  const docSuffix = docText.slice(to, to + ANCHOR_CONTEXT_RADIUS);
  const expectedPrefix = anchor.prefix.slice(-ANCHOR_CONTEXT_RADIUS);
  const expectedSuffix = anchor.suffix.slice(0, ANCHOR_CONTEXT_RADIUS);
  if (!ignoreHorizontalWhitespace) {
    return docPrefix.endsWith(expectedPrefix) && docSuffix.startsWith(expectedSuffix);
  }
  return (
    horizontalWhitespaceEndsWith(docPrefix, expectedPrefix) &&
    horizontalWhitespaceStartsWith(docSuffix, expectedSuffix)
  );
}

/**
 * Locates `oldText` in the live editor document.
 *
 * 1. The anchor's `[start_offset, end_offset]` slice matches exactly or up to
 *    horizontal-whitespace table-padding differences.
 * 2. Otherwise (user typed before the debounced buffer reconcile landed) the
 *    best occurrence wins: anchor-context (prefix/suffix) agreement first,
 *    then distance to `anchor.start_offset` (MIN-PLG-10). Falls back to
 *    horizontal-whitespace search if ordinal search finds 0 matches.
 * 3. Ambiguous or context-mismatched distant fallbacks throw instead of
 *    silently mutating the wrong occurrence — the daemon's closed-file path
 *    (ParleyWorkspaceService) does the same.
 * 4. No occurrence at all means the target text changed — throw without
 *    mutating anything.
 */
function resolveOldTextSpan(
  docText: string,
  anchor: MarkdownTextAnchor,
  oldText: string,
): ResolvedSpan {
  if (
    anchor.start_offset >= 0 &&
    anchor.start_offset < anchor.end_offset &&
    anchor.end_offset <= docText.length
  ) {
    const directSlice = docText.slice(anchor.start_offset, anchor.end_offset);
    if (
      directSlice === oldText ||
      (directSlice.length > 0 && horizontalWhitespaceEquals(directSlice, oldText))
    ) {
      return { from: anchor.start_offset, to: anchor.end_offset };
    }
  }

  let candidates: Array<{ from: number; to: number }> = [];
  let index = docText.indexOf(oldText);
  while (index >= 0) {
    candidates.push({ from: index, to: index + oldText.length });
    index = docText.indexOf(oldText, index + 1);
  }

  let usedWhitespaceTolerance = false;
  if (candidates.length === 0) {
    candidates = findAllHorizontalWhitespaceOccurrences(docText, oldText);
    usedWhitespaceTolerance = true;
  }

  if (candidates.length === 0) {
    throw new SuggestionConflictError(
      `Suggested old text no longer exists in the buffer; refresh or re-anchor the thread.`,
    );
  }

  const scored = candidates
    .map((span) => ({
      from: span.from,
      to: span.to,
      contextMatch: anchorContextMatches(
        docText,
        span.from,
        span.to,
        anchor,
        usedWhitespaceTolerance,
      ),
      distance: Math.abs(span.from - anchor.start_offset),
    }))
    .sort(
      (a, b) =>
        Number(b.contextMatch) - Number(a.contextMatch) || a.distance - b.distance,
    );

  const best = scored[0]!;
  const runnerUp = scored[1];
  if (
    runnerUp !== undefined &&
    runnerUp.contextMatch === best.contextMatch &&
    runnerUp.distance === best.distance
  ) {
    throw new SuggestionConflictError(
      `Suggested old text matches multiple locations with equal confidence; refresh or re-anchor the thread.`,
    );
  }
  if (!best.contextMatch && best.distance > oldText.length) {
    throw new SuggestionConflictError(
      `Suggested old text no longer matches its anchor context; refresh or re-anchor the thread.`,
    );
  }

  return { from: best.from, to: best.to };
}

export interface AcceptSuggestionParams {
  readonly vaultId: string;
  readonly filePath: string;
  readonly thread: CommentThread;
  readonly client: SuggestionDecisionClient;
  findOpenEditor(filePath: string): OpenEditorHandle | null;
}

/**
 * Two-path accept protocol (`docs/01-storage-and-anchoring.md` §5.3):
 * open editor → apply through CM6 (undo-safe) then record the decision with
 * `already_applied_in_editor: true`; closed file → let the daemon verify and
 * patch disk with `already_applied_in_editor: false`.
 */
export async function acceptThreadSuggestion(
  params: AcceptSuggestionParams,
): Promise<ThreadSummaryDto> {
  const { vaultId, filePath, thread, client, findOpenEditor } = params;

  if (thread.anchor.kind !== "markdown_text") {
    throw new SuggestionConflictError(
      `Thread ${thread.id} is anchored outside markdown text; cannot accept inline.`,
    );
  }
  const suggestion = thread.suggestion;
  if (!suggestion || suggestion.status !== "pending") {
    throw new SuggestionConflictError(`Thread ${thread.id} has no pending suggestion.`);
  }

  const editor = findOpenEditor(filePath);
  if (editor === null) {
    return client.decideSuggestion(vaultId, thread.id, suggestion.id, {
      action: "accept",
      already_applied_in_editor: false,
    });
  }

  const docText = editor.getDocText();
  const span = resolveOldTextSpan(docText, thread.anchor, suggestion.old_text);
  const replacement = suggestion.replacement_text.replace(/\r\n/g, "\n");

  editor.replaceRange(span.from, span.to, replacement);

  return client.decideSuggestion(vaultId, thread.id, suggestion.id, {
    action: "accept",
    already_applied_in_editor: true,
    applied_start_offset: span.from,
    applied_end_offset: span.to,
    document_text: editor.getDocText(),
  });
}

export interface RejectSuggestionParams {
  readonly vaultId: string;
  readonly thread: CommentThread;
  readonly client: SuggestionDecisionClient;
}

export async function rejectThreadSuggestion(
  params: RejectSuggestionParams,
): Promise<ThreadSummaryDto> {
  const suggestion = params.thread.suggestion;
  if (!suggestion) {
    throw new SuggestionConflictError(`Thread ${params.thread.id} has no suggestion to reject.`);
  }

  return params.client.decideSuggestion(params.vaultId, params.thread.id, suggestion.id, {
    action: "reject",
  });
}
