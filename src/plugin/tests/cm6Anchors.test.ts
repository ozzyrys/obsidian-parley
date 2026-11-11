import { EditorState, RangeSet } from "@codemirror/state";
import { EditorView, type DecorationSet } from "@codemirror/view";
import { describe, expect, it } from "vitest";
import type { CommentThread, ThreadAnchor } from "../src/protocol";
import {
  createParleyCm6Extension,
  setParleyEditorThreads,
} from "../src/anchors/cm6Extension";
import { buildMarkdownAnchorFromDoc, CONTEXT_RADIUS_UTF16 } from "../src/anchors/utf16Offsets";

const fileAnchor: ThreadAnchor = { kind: "file", status: "attached" };

function makeThread(overrides: Partial<CommentThread> = {}): CommentThread {
  return {
    id: overrides.id ?? `thr_${Math.random().toString(36).slice(2, 10)}`,
    status: "open",
    pending_state: "idle",
    active_batch_id: null,
    unread: false,
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-01T00:00:00Z",
    resolved_at: null,
    anchor: fileAnchor,
    messages: [],
    suggestion: null,
    ...overrides,
  };
}

describe("buildMarkdownAnchorFromDoc", () => {
  it("builds an attached anchor with line numbers and context slices", () => {
    const doc = "alpha\nbravo\ncharlie\n";
    const anchor = buildMarkdownAnchorFromDoc(doc, 6, 11);

    expect(anchor.kind).toBe("markdown_text");
    expect(anchor.status).toBe("attached");
    expect(anchor.exact).toBe("bravo");
    expect(anchor.current_text).toBe("bravo");
    expect(anchor.start_offset).toBe(6);
    expect(anchor.end_offset).toBe(11);
    expect(anchor.start_line).toBe(2);
    expect(anchor.end_line).toBe(2);
    expect(anchor.prefix).toBe("alpha\n");
    expect(anchor.suffix).toBe("\ncharlie\n");
  });

  it("computes inclusive multi-line boundaries", () => {
    const doc = "l1\nl2\nl3\n";
    const anchor = buildMarkdownAnchorFromDoc(doc, 3, 8);

    expect(anchor.exact).toBe("l2\nl3");
    expect(anchor.start_line).toBe(2);
    expect(anchor.end_line).toBe(3);
  });

  it("maps CRLF editor offsets into LF coordinates", () => {
    const doc = "a\r\nb\r\nc";
    const anchor = buildMarkdownAnchorFromDoc(doc, 3, 4);

    expect(anchor.exact).toBe("b");
    expect(anchor.start_offset).toBe(2);
    expect(anchor.end_offset).toBe(3);
    expect(anchor.start_line).toBe(2);
    expect(anchor.prefix).toBe("a\n");
    expect(anchor.suffix).toBe("\nc");
  });

  it("never splits a surrogate pair at the prefix boundary", () => {
    // 'x' x47, then 🚀 (D83D DE80 at 47/48), then 50 y's. from-48 lands on
    // the trailing surrogate at index 48.
    const doc = "x".repeat(47) + "🚀" + "y".repeat(50);
    const anchor = buildMarkdownAnchorFromDoc(doc, 96, 97);

    expect(anchor.prefix).toBe("y".repeat(CONTEXT_RADIUS_UTF16 - 1));
    expect(anchor.prefix.includes("\ud83d")).toBe(false);
    expect(anchor.prefix.includes("\ude80")).toBe(false);
  });

  it("never splits a surrogate pair at the suffix boundary", () => {
    // 'x' x48, then 🚀 (D83D DE80 at 48/49), then 60 y's. to+48 lands right
    // after the leading surrogate at index 48, so the pair must drop out whole.
    const doc = "x".repeat(48) + "🚀" + "y".repeat(60);
    const anchor = buildMarkdownAnchorFromDoc(doc, 0, 1);

    expect(anchor.suffix).toBe("x".repeat(CONTEXT_RADIUS_UTF16 - 1));
    expect(anchor.suffix.includes("\ud83d")).toBe(false);
    expect(anchor.suffix.includes("\ude80")).toBe(false);
  });

  it("clamps context to document ends", () => {
    const doc = "short";
    const anchor = buildMarkdownAnchorFromDoc(doc, 2, 4);

    expect(anchor.exact).toBe("or");
    expect(anchor.prefix).toBe("sh");
    expect(anchor.suffix).toBe("t");
  });

  it("rejects invalid ranges", () => {
    const doc = "abc";
    expect(() => buildMarkdownAnchorFromDoc(doc, 2, 1)).toThrow();
    expect(() => buildMarkdownAnchorFromDoc(doc, 0, 4)).toThrow();
    expect(() => buildMarkdownAnchorFromDoc(doc, -1, 1)).toThrow();
    expect(() => buildMarkdownAnchorFromDoc(doc, 0.5, 2)).toThrow();
  });
});

describe("parley CM6 StateField", () => {
  function makeExtension() {
    return createParleyCm6Extension({
      onSelectThread: () => {},
      onAcceptSuggestion: () => {},
      onRejectSuggestion: () => {},
      onBufferChanged: () => {},
    });
  }

  it("accepts overlapping thread ranges without throwing (sorted DecorationSet)", () => {
    const { extension, anchorField } = makeExtension();
    const state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    const next = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [
          makeThread({
            id: "thr_a",
            anchor: {
              kind: "markdown_text",
              status: "attached",
              exact: "12345",
              current_text: "12345",
              prefix: "0",
              suffix: "6789",
              start_offset: 1,
              end_offset: 6,
              start_line: 1,
              end_line: 1,
            },
          }),
          makeThread({
            id: "thr_b",
            anchor: {
              kind: "markdown_text",
              status: "attached",
              exact: "34567",
              current_text: "34567",
              prefix: "012",
              suffix: "89",
              start_offset: 3,
              end_offset: 8,
              start_line: 1,
              end_line: 1,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    const data = next.field(anchorField);
    expect(data.items).toHaveLength(2);
    let rangeCount = 0;
    data.deco.between(0, next.doc.length, () => {
      rangeCount++;
    });
    expect(rangeCount).toBeGreaterThanOrEqual(2);
  });

  it("maps anchor spans when text is inserted above them", () => {
    const { extension, anchorField } = makeExtension();
    const state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    let next = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [
          makeThread({
            id: "thr_a",
            anchor: {
              kind: "markdown_text",
              status: "attached",
              exact: "34567",
              current_text: "34567",
              prefix: "012",
              suffix: "89",
              start_offset: 3,
              end_offset: 8,
              start_line: 1,
              end_line: 1,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    expect(next.field(anchorField).items[0]).toMatchObject({ from: 3, to: 8 });

    next = next.update({ changes: { from: 0, to: 0, insert: "ABCDEFGHIJ" } }).state;

    const mapped = next.field(anchorField).items[0];
    expect(mapped?.from).toBe(13);
    expect(mapped?.to).toBe(18);
  });

  it("renders a deletion mark and inline widget for pending suggestions", () => {
    const { extension, anchorField } = makeExtension();
    const state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    const next = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [
          makeThread({
            id: "thr_a",
            anchor: {
              kind: "markdown_text",
              status: "attached",
              exact: "34567",
              current_text: "34567",
              prefix: "012",
              suffix: "89",
              start_offset: 3,
              end_offset: 8,
              start_line: 1,
              end_line: 1,
            },
            suggestion: {
              id: "sug_1",
              source_message_id: null,
              old_text: "34567",
              replacement_text: "99999",
              status: "pending",
              diff_spans: [
                { kind: "delete", text: "34567" },
                { kind: "insert", text: "99999" },
              ],
              created_at: "2026-01-01T00:00:00Z",
              resolved_at: null,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    const data = next.field(anchorField);
    let sawSuggestMark = false;
    let sawWidget = false;

    data.deco.between(0, next.doc.length, (_from, _to, value) => {
      const spec = value.spec as { class?: string; widget?: unknown };
      if (spec.class === "parley-cm-suggest-del") {
        sawSuggestMark = true;
      }
      if (spec.widget !== undefined) {
        sawWidget = true;
      }
    });

    expect(sawSuggestMark).toBe(true);
    expect(sawWidget).toBe(true);
  });

  it("skips orphaned anchors and resolved threads", () => {
    const { extension, anchorField } = makeExtension();
    const state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    const next = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [
          makeThread({
            id: "thr_orphaned",
            status: "resolved",
            anchor: {
              kind: "markdown_text",
              status: "orphaned",
              exact: "123",
              current_text: "123",
              prefix: "",
              suffix: "",
              start_offset: 1,
              end_offset: 4,
              start_line: 1,
              end_line: 1,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    expect(next.field(anchorField).items).toEqual([]);
  });

  it("publishes anchor decorations to the EditorView.decorations facet", () => {
    // Regression: a StateField alone is invisible to the view's render loop;
    // the decoration set must be published on the decorations facet or marks
    // never reach the DOM.
    const { extension } = makeExtension();
    const state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    const next = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [
          makeThread({
            id: "thr_a",
            anchor: {
              kind: "markdown_text",
              status: "attached",
              exact: "34567",
              current_text: "34567",
              prefix: "012",
              suffix: "89",
              start_offset: 3,
              end_offset: 8,
              start_line: 1,
              end_line: 1,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    const sets = next
      .facet(EditorView.decorations)
      .filter((d): d is DecorationSet => typeof d !== "function");
    const ranges: Array<[number, number]> = [];
    RangeSet.join(sets).between(0, next.doc.length, (from, to) => {
      ranges.push([from, to]);
    });
    expect(ranges).toContainEqual([3, 8]);
  });
});
