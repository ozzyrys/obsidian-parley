import { describe, expect, it } from "vitest";
import type { DiffSpan, ThreadSuggestion } from "../src/protocol";
import {
  alignDiffSpansToDocSlice,
  coalesceDiffSpans,
  compactDiffSpans,
  diffSpansMatchOldText,
  findAllHorizontalWhitespaceOccurrences,
  horizontalWhitespaceEndsWith,
  horizontalWhitespaceEquals,
  horizontalWhitespaceStartsWith,
  resolveInlineSuggestionSpans,
} from "../src/ui/diffSpans";

function reconstructOld(spans: readonly DiffSpan[]): string {
  return spans
    .filter((s) => s.kind !== "insert")
    .map((s) => s.text)
    .join("");
}

function reconstructNew(spans: readonly DiffSpan[]): string {
  return spans
    .filter((s) => s.kind !== "delete")
    .map((s) => s.text)
    .join("");
}

function makeSuggestion(overrides: Partial<ThreadSuggestion> = {}): ThreadSuggestion {
  return {
    id: "sug_1",
    source_message_id: null,
    old_text: "an external factor",
    replacement_text: "a physical landmark",
    status: "pending",
    diff_spans: null,
    created_at: "2026-01-01T00:00:00Z",
    resolved_at: null,
    ...overrides,
  };
}

describe("coalesceDiffSpans", () => {
  it("coalesces horizontal-whitespace bridges across multi-word replacements", () => {
    const raw: DiffSpan[] = [
      { kind: "delete", text: "an" },
      { kind: "insert", text: "a" },
      { kind: "equal", text: " " },
      { kind: "delete", text: "external" },
      { kind: "insert", text: "physical" },
      { kind: "equal", text: " " },
      { kind: "delete", text: "factor" },
      { kind: "insert", text: "landmark" },
    ];

    const coalesced = coalesceDiffSpans(raw);
    expect(coalesced).toEqual([
      { kind: "delete", text: "an external factor" },
      { kind: "insert", text: "a physical landmark" },
    ]);
    expect(reconstructOld(coalesced)).toBe("an external factor");
    expect(reconstructNew(coalesced)).toBe("a physical landmark");
  });

  it("preserves surrounding equal spans for partial word edits", () => {
    const raw: DiffSpan[] = [
      { kind: "equal", text: "after " },
      { kind: "delete", text: "30" },
      { kind: "insert", text: "25 monotonic" },
      { kind: "equal", text: " seconds" },
    ];

    const coalesced = coalesceDiffSpans(raw);
    expect(coalesced).toEqual(raw);
    expect(reconstructOld(coalesced)).toBe("after 30 seconds");
    expect(reconstructNew(coalesced)).toBe("after 25 monotonic seconds");
  });

  it("preserves newline equal spans while coalescing horizontal spaces per line", () => {
    const raw: DiffSpan[] = [
      { kind: "delete", text: "line" },
      { kind: "insert", text: "row" },
      { kind: "equal", text: " " },
      { kind: "delete", text: "one" },
      { kind: "insert", text: "1" },
      { kind: "equal", text: "\n" },
      { kind: "delete", text: "line" },
      { kind: "insert", text: "row" },
      { kind: "equal", text: " " },
      { kind: "delete", text: "two" },
      { kind: "insert", text: "2" },
    ];

    const coalesced = coalesceDiffSpans(raw);
    expect(coalesced).toEqual([
      { kind: "delete", text: "line one" },
      { kind: "insert", text: "row 1" },
      { kind: "equal", text: "\n" },
      { kind: "delete", text: "line two" },
      { kind: "insert", text: "row 2" },
    ]);
    expect(reconstructOld(coalesced)).toBe("line one\nline two");
    expect(reconstructNew(coalesced)).toBe("row 1\nrow 2");
  });

  it("does not invent fake insert spans for pure deletions bridged by spaces", () => {
    const raw: DiffSpan[] = [
      { kind: "delete", text: "foo" },
      { kind: "equal", text: " " },
      { kind: "delete", text: "bar" },
    ];

    const coalesced = coalesceDiffSpans(raw);
    expect(coalesced).toEqual(raw);
    expect(coalesced.some((s) => s.kind === "insert")).toBe(false);
    expect(reconstructOld(coalesced)).toBe("foo bar");
    expect(reconstructNew(coalesced)).toBe(" ");
  });

  it("does not invent fake delete spans for pure insertions bridged by spaces", () => {
    const raw: DiffSpan[] = [
      { kind: "insert", text: "foo" },
      { kind: "equal", text: " " },
      { kind: "insert", text: "bar" },
    ];

    const coalesced = coalesceDiffSpans(raw);
    expect(coalesced).toEqual(raw);
    expect(coalesced.some((s) => s.kind === "delete")).toBe(false);
    expect(reconstructOld(coalesced)).toBe(" ");
    expect(reconstructNew(coalesced)).toBe("foo bar");
  });

  it("merges adjacent same-kind spans and drops empty spans", () => {
    const raw: DiffSpan[] = [
      { kind: "equal", text: "" },
      { kind: "delete", text: "hello " },
      { kind: "delete", text: "world" },
      { kind: "insert", text: "" },
      { kind: "insert", text: "hi" },
    ];

    expect(coalesceDiffSpans(raw)).toEqual([
      { kind: "delete", text: "hello world" },
      { kind: "insert", text: "hi" },
    ]);
  });
});

describe("diffSpansMatchOldText", () => {
  it("returns true when equal + delete spans match old_text verbatim", () => {
    const spans: DiffSpan[] = [
      { kind: "equal", text: "Keep " },
      { kind: "delete", text: "old" },
      { kind: "insert", text: "new" },
      { kind: "equal", text: " end." },
    ];
    expect(diffSpansMatchOldText(spans, "Keep old end.")).toBe(true);
  });

  it("returns false on empty spans or mismatch", () => {
    expect(diffSpansMatchOldText([], "")).toBe(false);
    expect(
      diffSpansMatchOldText([{ kind: "equal", text: "wrong" }], "right"),
    ).toBe(false);
  });
});

describe("resolveInlineSuggestionSpans", () => {
  it("uses coalesced diff_spans when valid", () => {
    const suggestion = makeSuggestion({
      diff_spans: [
        { kind: "delete", text: "an" },
        { kind: "insert", text: "a" },
        { kind: "equal", text: " " },
        { kind: "delete", text: "external" },
        { kind: "insert", text: "physical" },
        { kind: "equal", text: " " },
        { kind: "delete", text: "factor" },
        { kind: "insert", text: "landmark" },
      ],
    });
    expect(resolveInlineSuggestionSpans(suggestion)).toEqual([
      { kind: "delete", text: "an external factor" },
      { kind: "insert", text: "a physical landmark" },
    ]);
  });

  it("falls back to old_text/replacement_text when diff_spans is missing or stale", () => {
    expect(resolveInlineSuggestionSpans(makeSuggestion({ diff_spans: null }))).toEqual([
      { kind: "delete", text: "an external factor" },
      { kind: "insert", text: "a physical landmark" },
    ]);

    expect(
      resolveInlineSuggestionSpans(
        makeSuggestion({
          diff_spans: [{ kind: "equal", text: "stale text" }],
        }),
      ),
    ).toEqual([
      { kind: "delete", text: "an external factor" },
      { kind: "insert", text: "a physical landmark" },
    ]);

    expect(
      resolveInlineSuggestionSpans(
        makeSuggestion({
          diff_spans: [
            { kind: "delete", text: "an external factor" },
            { kind: "insert", text: "stale replacement" },
          ],
        }),
      ),
    ).toEqual([
      { kind: "delete", text: "an external factor" },
      { kind: "insert", text: "a physical landmark" },
    ]);
  });
});

describe("compactDiffSpans", () => {
  it("leaves short equal spans untouched", () => {
    const spans: DiffSpan[] = [
      { kind: "equal", text: "short prefix " },
      { kind: "insert", text: "added" },
      { kind: "equal", text: "." },
    ];
    expect(compactDiffSpans(spans)).toEqual(spans);
  });

  it("trims long leading, middle, and trailing equal spans with ellipses", () => {
    const spans: DiffSpan[] = [
      { kind: "equal", text: "This is a very long leading equal context sentence before the edit " },
      { kind: "delete", text: "old" },
      { kind: "equal", text: " and here is a very long middle equal bridge separating two changes " },
      { kind: "insert", text: "new" },
      { kind: "equal", text: " followed by a very long trailing equal context sentence." },
    ];

    const compacted = compactDiffSpans(spans, 12, 8);
    expect(compacted[0]?.text).toBe("…re the edit ");
    expect(compacted[1]).toEqual({ kind: "delete", text: "old" });
    expect(compacted[2]?.text).toBe(" and her … changes ");
    expect(compacted[3]).toEqual({ kind: "insert", text: "new" });
    expect(compacted[4]?.text).toBe(" followed by…");
  });

  it("handles zero context length and avoids splitting surrogate pairs", () => {
    const spans: DiffSpan[] = [
      { kind: "equal", text: "prefix 🚀" },
      { kind: "insert", text: "added" },
      { kind: "equal", text: "🚀 suffix" },
    ];
    const zeroed = compactDiffSpans(spans, 0, 0);
    expect(zeroed[0]?.text).toBe("…");
    expect(zeroed[2]?.text).toBe("…");

    const surr = compactDiffSpans(spans, 1, 1);
    expect(surr[0]?.text).toBe("…");
    expect(surr[2]?.text).toBe("…");
  });
});

describe("horizontal whitespace matching and alignment", () => {
  it("treats contiguous space/tab runs as equivalent while keeping newlines and word boundaries strict", () => {
    expect(horizontalWhitespaceEquals("| a | b |", "| a   |\t b   |")).toBe(true);
    expect(horizontalWhitespaceEquals("a b", "ab")).toBe(false);
    expect(horizontalWhitespaceEquals("a\nb", "a b")).toBe(false);
    expect(horizontalWhitespaceEquals("   ", " ")).toBe(false);
  });

  it("finds padded markdown table row occurrences and checks prefix/suffix contexts", () => {
    const doc =
      "| col1   | col2   |\n" +
      "| a      | b      |\n" +
      "| c      | d      |\n";
    expect(findAllHorizontalWhitespaceOccurrences(doc, "| a | b |")).toEqual([
      { from: 20, to: 39 },
    ]);
    expect(findAllHorizontalWhitespaceOccurrences("a   b", "   ")).toEqual([]);
    expect(horizontalWhitespaceEndsWith("| col1   | col2   |\n", "| col1 | col2 |\n")).toBe(true);
    expect(horizontalWhitespaceStartsWith("\n| c      | d      |\n", "\n| c | d |")).toBe(true);
  });

  it("aligns diff spans onto a padded doc slice and returns null on mismatch", () => {
    const spans: DiffSpan[] = [
      { kind: "equal", text: "| a | " },
      { kind: "delete", text: "b" },
      { kind: "insert", text: "B" },
      { kind: "equal", text: " |" },
    ];
    const paddedSlice = "| a      | b      |";
    const aligned = alignDiffSpansToDocSlice(spans, paddedSlice);
    expect(aligned).toEqual([
      { kind: "equal", text: "| a      | " },
      { kind: "delete", text: "b" },
      { kind: "insert", text: "B" },
      { kind: "equal", text: "      |" },
    ]);

    expect(alignDiffSpansToDocSlice(spans, "| a      | X      |")).toBeNull();
  });
});
