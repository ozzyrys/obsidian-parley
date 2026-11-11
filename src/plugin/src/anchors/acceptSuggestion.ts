import type {
  CommentThread,
  MarkdownTextAnchor,
  SuggestionDecisionRequestDto,
  ThreadSummaryDto,
} from "../protocol";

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

/**
 * Locates `oldText` in the live editor document.
 *
 * 1. The anchor's `[start_offset, end_offset]` slice must match exactly.
 * 2. Otherwise (user typed before the debounced buffer reconcile landed) a
 *    single unambiguous occurrence is used; with several occurrences the one
 *    nearest to `anchor.start_offset` wins.
 * 3. No occurrence at all means the target text changed — throw without
 *    mutating anything.
 */
function resolveOldTextSpan(
  docText: string,
  anchor: MarkdownTextAnchor,
  oldText: string,
): ResolvedSpan {
  if (docText.slice(anchor.start_offset, anchor.end_offset) === oldText) {
    return { from: anchor.start_offset, to: anchor.end_offset };
  }

  const candidates: number[] = [];
  let index = docText.indexOf(oldText);
  while (index >= 0) {
    candidates.push(index);
    index = docText.indexOf(oldText, index + 1);
  }

  if (candidates.length === 0) {
    throw new SuggestionConflictError(
      `Suggested old text no longer exists in the buffer; refresh or re-anchor the thread.`,
    );
  }

  // Safe: the empty case threw above, so at least one candidate exists.
  let best = candidates[0] as number;
  let bestDistance = Math.abs(best - anchor.start_offset);
  for (const candidate of candidates.slice(1)) {
    const distance = Math.abs(candidate - anchor.start_offset);
    if (distance < bestDistance) {
      best = candidate;
      bestDistance = distance;
    }
  }

  return { from: best, to: best + oldText.length };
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
