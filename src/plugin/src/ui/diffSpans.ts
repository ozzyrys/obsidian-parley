import type { DiffSpan, ThreadSuggestion } from "../protocol";

interface ChangedRun {
  kind: "changed";
  delText: string;
  insText: string;
}

interface EqualSegment {
  kind: "equal";
  text: string;
}

type DiffSegment = ChangedRun | EqualSegment;

/**
 * Normalizes a diff-span stream by merging adjacent same-kind spans and
 * coalescing horizontal-whitespace-only `equal` bridges between changed runs
 * when combining them involves both deletions and insertions.
 */
export function coalesceDiffSpans(spans: readonly DiffSpan[]): DiffSpan[] {
  const merged: DiffSpan[] = [];
  for (const span of spans) {
    if (span.text.length === 0) {
      continue;
    }
    const prev = merged[merged.length - 1];
    if (prev && prev.kind === span.kind) {
      merged[merged.length - 1] = { kind: span.kind, text: prev.text + span.text };
    } else {
      merged.push({ kind: span.kind, text: span.text });
    }
  }

  if (merged.length === 0) {
    return [];
  }

  // Partition into maximal runs of `{ delete | insert }` separated by `equal`.
  const segments: DiffSegment[] = [];
  for (const span of merged) {
    if (span.kind === "equal") {
      segments.push({ kind: "equal", text: span.text });
      continue;
    }
    const prev = segments[segments.length - 1];
    if (prev && prev.kind === "changed") {
      if (span.kind === "delete") {
        prev.delText += span.text;
      } else {
        prev.insText += span.text;
      }
    } else {
      segments.push({
        kind: "changed",
        delText: span.kind === "delete" ? span.text : "",
        insText: span.kind === "insert" ? span.text : "",
      });
    }
  }

  // Coalesce horizontal-whitespace-only `equal` bridges between two changed runs
  // when combining them involves both deletions and insertions (never invent
  // fake inserts for pure-delete runs or fake deletes for pure-insert runs).
  const coalescedSegments: DiffSegment[] = [];
  let i = 0;
  while (i < segments.length) {
    const current = segments[i]!;
    if (current.kind !== "changed") {
      coalescedSegments.push(current);
      i++;
      continue;
    }

    const combined: ChangedRun = {
      kind: "changed",
      delText: current.delText,
      insText: current.insText,
    };

    while (i + 2 < segments.length) {
      const bridge = segments[i + 1]!;
      const next = segments[i + 2]!;
      if (
        bridge.kind !== "equal" ||
        next.kind !== "changed" ||
        !/^[ \t]+$/.test(bridge.text)
      ) {
        break;
      }

      const hasDelete = combined.delText.length > 0 || next.delText.length > 0;
      const hasInsert = combined.insText.length > 0 || next.insText.length > 0;
      if (!hasDelete || !hasInsert) {
        break;
      }

      combined.delText += bridge.text + next.delText;
      combined.insText += bridge.text + next.insText;
      i += 2;
    }

    coalescedSegments.push(combined);
    i++;
  }

  const result: DiffSpan[] = [];
  for (const seg of coalescedSegments) {
    if (seg.kind === "equal") {
      result.push({ kind: "equal", text: seg.text });
    } else {
      if (seg.delText.length > 0) {
        result.push({ kind: "delete", text: seg.delText });
      }
      if (seg.insText.length > 0) {
        result.push({ kind: "insert", text: seg.insText });
      }
    }
  }

  return result;
}

/**
 * Returns true iff `spans` is non-empty and concatenating its `equal` and
 * `delete` spans reconstructs `oldText` verbatim.
 */
export function diffSpansMatchOldText(spans: readonly DiffSpan[], oldText: string): boolean {
  if (spans.length === 0) {
    return false;
  }
  let reconstructed = "";
  for (const span of spans) {
    if (span.kind !== "insert") {
      reconstructed += span.text;
    }
  }
  return reconstructed === oldText;
}

/**
 * Returns true iff `spans` is non-empty and reconstructs both `oldText` and
 * `replacementText` verbatim.
 */
export function diffSpansMatchSuggestion(
  spans: readonly DiffSpan[],
  oldText: string,
  replacementText: string,
): boolean {
  if (spans.length === 0) {
    return false;
  }
  let oldAcc = "";
  let newAcc = "";
  for (const span of spans) {
    if (span.kind !== "insert") {
      oldAcc += span.text;
    }
    if (span.kind !== "delete") {
      newAcc += span.text;
    }
  }
  return oldAcc === oldText && newAcc === replacementText;
}

/**
 * Resolves the display/inline diff spans for a suggestion, coalescing valid
 * `diff_spans` or falling back to a delete+insert pair from `old_text` /
 * `replacement_text`.
 */
export function resolveInlineSuggestionSpans(suggestion: ThreadSuggestion): DiffSpan[] {
  if (
    suggestion.diff_spans &&
    suggestion.diff_spans.length > 0 &&
    diffSpansMatchSuggestion(
      suggestion.diff_spans,
      suggestion.old_text,
      suggestion.replacement_text,
    )
  ) {
    return coalesceDiffSpans(suggestion.diff_spans);
  }

  const fallback: DiffSpan[] = [];
  if (suggestion.old_text.length > 0) {
    fallback.push({ kind: "delete", text: suggestion.old_text });
  }
  if (suggestion.replacement_text.length > 0) {
    fallback.push({ kind: "insert", text: suggestion.replacement_text });
  }
  return fallback;
}

function isLowSurrogate(code: number): boolean {
  return code >= 0xdc00 && code <= 0xdfff;
}

function isHighSurrogate(code: number): boolean {
  return code >= 0xd800 && code <= 0xdbff;
}

function sliceHeadSafe(text: string, count: number): string {
  if (count <= 0) {
    return "";
  }
  if (count >= text.length) {
    return text;
  }
  let end = count;
  if (isHighSurrogate(text.charCodeAt(end - 1)) && isLowSurrogate(text.charCodeAt(end))) {
    end -= 1;
  }
  return text.slice(0, end);
}

function sliceTailSafe(text: string, count: number): string {
  if (count <= 0) {
    return "";
  }
  if (count >= text.length) {
    return text;
  }
  let start = text.length - count;
  if (isLowSurrogate(text.charCodeAt(start)) && isHighSurrogate(text.charCodeAt(start - 1))) {
    start += 1;
  }
  return text.slice(start);
}

/**
 * Shortens long `equal` spans in compact preview contexts so the actual change
 * remains visible without truncating the diff itself.
 */
export function compactDiffSpans(
  spans: readonly DiffSpan[],
  edgeContextChars = 24,
  midContextChars = 12,
): DiffSpan[] {
  const hasChange = spans.some((span) => span.kind !== "equal");
  if (!hasChange) {
    return spans.map((span) => ({ ...span }));
  }

  const lastIdx = spans.length - 1;
  return spans.map((span, idx) => {
    if (span.kind !== "equal") {
      return { ...span };
    }
    if (idx === 0) {
      if (span.text.length > edgeContextChars + 4) {
        return { kind: "equal", text: "…" + sliceTailSafe(span.text, edgeContextChars) };
      }
      return { ...span };
    }
    if (idx === lastIdx) {
      if (span.text.length > edgeContextChars + 4) {
        return { kind: "equal", text: sliceHeadSafe(span.text, edgeContextChars) + "…" };
      }
      return { ...span };
    }
    if (span.text.length > midContextChars * 2 + 6) {
      return {
        kind: "equal",
        text:
          sliceHeadSafe(span.text, midContextChars) +
          " … " +
          sliceTailSafe(span.text, midContextChars),
      };
    }
    return { ...span };
  });
}

function isHorizontalWhitespaceCode(code: number): boolean {
  return code === 0x20 || code === 0x09;
}

function hasNonHorizontalWhitespace(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    if (!isHorizontalWhitespaceCode(text.charCodeAt(i))) {
      return true;
    }
  }
  return false;
}

/**
 * Compares two strings while treating any contiguous run of horizontal
 * whitespace (`' '` or `'\t'`) as equivalent, keeping line breaks strict and
 * requiring at least one horizontal whitespace char on both sides whenever
 * whitespace is present.
 */
export function horizontalWhitespaceEquals(a: string, b: string): boolean {
  if (a === b) {
    return true;
  }
  if (!hasNonHorizontalWhitespace(a) || !hasNonHorizontalWhitespace(b)) {
    return false;
  }

  let i = 0;
  let j = 0;
  while (i < a.length && j < b.length) {
    if (
      isHorizontalWhitespaceCode(a.charCodeAt(i)) &&
      isHorizontalWhitespaceCode(b.charCodeAt(j))
    ) {
      while (i < a.length && isHorizontalWhitespaceCode(a.charCodeAt(i))) {
        i++;
      }
      while (j < b.length && isHorizontalWhitespaceCode(b.charCodeAt(j))) {
        j++;
      }
    } else if (a.charCodeAt(i) === b.charCodeAt(j)) {
      i++;
      j++;
    } else {
      return false;
    }
  }

  return i === a.length && j === b.length;
}

/**
 * Finds all `[from, to)` ranges in `haystack` matching `needle` under
 * horizontal-whitespace normalization (`[ \t]+` collapsed to `' '`).
 */
export function findAllHorizontalWhitespaceOccurrences(
  haystack: string,
  needle: string,
): Array<{ from: number; to: number }> {
  const results: Array<{ from: number; to: number }> = [];
  if (needle.length === 0 || haystack.length === 0 || !hasNonHorizontalWhitespace(needle)) {
    return results;
  }

  let collapsedNeedle = "";
  let inSpace = false;
  for (let i = 0; i < needle.length; i++) {
    const code = needle.charCodeAt(i);
    if (isHorizontalWhitespaceCode(code)) {
      if (!inSpace) {
        collapsedNeedle += " ";
        inSpace = true;
      }
    } else {
      collapsedNeedle += needle[i]!;
      inSpace = false;
    }
  }

  let collapsedHaystack = "";
  const origStart: number[] = [];
  const origEnd: number[] = [];
  let k = 0;
  while (k < haystack.length) {
    if (isHorizontalWhitespaceCode(haystack.charCodeAt(k))) {
      const runStart = k;
      k++;
      while (k < haystack.length && isHorizontalWhitespaceCode(haystack.charCodeAt(k))) {
        k++;
      }
      collapsedHaystack += " ";
      origStart.push(runStart);
      origEnd.push(k);
    } else {
      collapsedHaystack += haystack[k]!;
      origStart.push(k);
      origEnd.push(k + 1);
      k++;
    }
  }

  if (collapsedHaystack.length < collapsedNeedle.length) {
    return results;
  }

  let searchFrom = 0;
  while (searchFrom <= collapsedHaystack.length - collapsedNeedle.length) {
    const idx = collapsedHaystack.indexOf(collapsedNeedle, searchFrom);
    if (idx < 0) {
      break;
    }
    results.push({
      from: origStart[idx]!,
      to: origEnd[idx + collapsedNeedle.length - 1]!,
    });
    searchFrom = idx + 1;
  }

  return results;
}

/**
 * Returns true when `haystack` ends with `suffix` under horizontal-whitespace
 * normalization.
 */
export function horizontalWhitespaceEndsWith(haystack: string, suffix: string): boolean {
  if (suffix.length === 0 || haystack.endsWith(suffix)) {
    return true;
  }
  let i = haystack.length - 1;
  let j = suffix.length - 1;
  while (i >= 0 && j >= 0) {
    if (
      isHorizontalWhitespaceCode(haystack.charCodeAt(i)) &&
      isHorizontalWhitespaceCode(suffix.charCodeAt(j))
    ) {
      while (i >= 0 && isHorizontalWhitespaceCode(haystack.charCodeAt(i))) {
        i--;
      }
      while (j >= 0 && isHorizontalWhitespaceCode(suffix.charCodeAt(j))) {
        j--;
      }
    } else if (haystack.charCodeAt(i) === suffix.charCodeAt(j)) {
      i--;
      j--;
    } else {
      return false;
    }
  }
  return j < 0;
}

/**
 * Returns true when `haystack` starts with `prefix` under horizontal-whitespace
 * normalization.
 */
export function horizontalWhitespaceStartsWith(haystack: string, prefix: string): boolean {
  if (prefix.length === 0 || haystack.startsWith(prefix)) {
    return true;
  }
  let i = 0;
  let j = 0;
  while (i < haystack.length && j < prefix.length) {
    if (
      isHorizontalWhitespaceCode(haystack.charCodeAt(i)) &&
      isHorizontalWhitespaceCode(prefix.charCodeAt(j))
    ) {
      while (i < haystack.length && isHorizontalWhitespaceCode(haystack.charCodeAt(i))) {
        i++;
      }
      while (j < prefix.length && isHorizontalWhitespaceCode(prefix.charCodeAt(j))) {
        j++;
      }
    } else if (haystack.charCodeAt(i) === prefix.charCodeAt(j)) {
      i++;
      j++;
    } else {
      return false;
    }
  }
  return j === prefix.length;
}

/**
 * Aligns `equal` and `delete` spans computed against `old_text` onto a live
 * `docSlice` that differs only in horizontal whitespace runs, returning spans
 * whose `equal + delete` text sums to `docSlice` verbatim (or `null` on mismatch).
 */
export function alignDiffSpansToDocSlice(
  spans: readonly DiffSpan[],
  docSlice: string,
): DiffSpan[] | null {
  const aligned: DiffSpan[] = [];
  let docIdx = 0;

  for (const span of spans) {
    if (span.kind === "insert") {
      aligned.push({ kind: "insert", text: span.text });
      continue;
    }

    const startDocIdx = docIdx;
    let sIdx = 0;
    while (sIdx < span.text.length) {
      if (docIdx >= docSlice.length) {
        return null;
      }
      if (
        isHorizontalWhitespaceCode(span.text.charCodeAt(sIdx)) &&
        isHorizontalWhitespaceCode(docSlice.charCodeAt(docIdx))
      ) {
        while (sIdx < span.text.length && isHorizontalWhitespaceCode(span.text.charCodeAt(sIdx))) {
          sIdx++;
        }
        while (docIdx < docSlice.length && isHorizontalWhitespaceCode(docSlice.charCodeAt(docIdx))) {
          docIdx++;
        }
      } else if (span.text.charCodeAt(sIdx) === docSlice.charCodeAt(docIdx)) {
        sIdx++;
        docIdx++;
      } else {
        return null;
      }
    }

    aligned.push({ kind: span.kind, text: docSlice.slice(startDocIdx, docIdx) });
  }

  return docIdx === docSlice.length ? aligned : null;
}
