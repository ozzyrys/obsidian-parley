import { EditorSelection, EditorState, RangeSet } from "@codemirror/state";
import { EditorView, showTooltip, type DecorationSet, type Tooltip } from "@codemirror/view";
import { describe, expect, it } from "vitest";
import type { CommentThread, ThreadAnchor } from "../src/protocol";
import {
  createParleyCm6Extension,
  setParleyEditorThreads,
  setParleyInlineThread,
} from "../src/anchors/cm6Extension";
import { buildMarkdownAnchorFromDoc, CONTEXT_RADIUS_UTF16 } from "../src/anchors/utf16Offsets";
import type { ParleyStore } from "../src/state/store";
import type { ParleyThreadsController } from "../src/ui/ThreadsSidebar";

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

  it("skips the suggestion widget when the mapped slice no longer equals old_text (MIN-PLG-8)", () => {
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
              status: "drifted",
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
              // The buffer moved on: the anchored slice is "34567", not this.
              old_text: "99999",
              replacement_text: "00000",
              status: "pending",
              diff_spans: null,
              created_at: "2026-01-01T00:00:00Z",
              resolved_at: null,
            },
          }),
        ],
        selectedThreadId: null,
      }),
    }).state;

    // The anchor mark still shows the thread location …
    const data = next.field(anchorField);
    expect(data.items[0]).toMatchObject({ from: 3, to: 8 });

    // … but no delete-mark or Accept/Reject widget for text that isn't there.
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

    expect(sawSuggestMark).toBe(false);
    expect(sawWidget).toBe(false);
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

/** Collects block-widget ranges from a decoration set (position + side). */
function widgetRanges(deco: DecorationSet, docLength: number): Array<{ from: number; side: number }> {
  const found: Array<{ from: number; side: number }> = [];
  deco.between(0, docLength, (from, _to, value) => {
    const spec = (value as unknown as { spec?: { widget?: unknown; side?: number } }).spec;
    if (spec?.widget) {
      found.push({ from, side: spec.side ?? 0 });
    }
  });
  return found;
}

describe("parley CM6 inline thread card", () => {
  const threadA: CommentThread = {
    ...makeThread({ id: "thr_a" }),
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
  };

  function makeCardController(): ParleyThreadsController {
    // State-level tests never render the widget DOM, so the store is unused.
    return {
      store: null as unknown as ParleyStore,
      getPresets: () => [],
      getDefaultAutoSubmit: () => false,
      openCommentForActiveSelection: () => {},
      openFileCommentForActiveNote: () => {},
      savePendingNewThread: async () => {},
      cancelPendingNewThread: () => {},
      jumpToThread: async () => {},
      replyToThread: async () => {},
      updateComment: async () => {},
      deleteComment: async () => {},
      sendThreadBatch: async () => {},
      unsendThread: async () => {},
      resendThread: async () => {},
      acceptSuggestion: async () => {},
      rejectSuggestion: async () => {},
      setResolved: async () => {},
      reanchorToSelection: async () => {},
      deleteThread: async () => {},
      markThreadRead: async () => {},
      closeInlineThread: () => {},
      dispatchBatch: async () => {},
      refreshAllThreads: async () => {},
    };
  }

  function makeCardExtension(controller?: ParleyThreadsController) {
    return createParleyCm6Extension({
      onSelectThread: () => {},
      onAcceptSuggestion: () => {},
      onRejectSuggestion: () => {},
      onBufferChanged: () => {},
      inlineCardController: controller,
    });
  }

  function pushThreads(state: EditorState, threads: readonly CommentThread[]): EditorState {
    return state.update({
      effects: setParleyEditorThreads.of({ filePath: "notes/a.md", threads, selectedThreadId: null }),
    }).state;
  }

  it("adds a block card widget at the end of the anchored line when opened inline", () => {
    const { extension, anchorField } = makeCardExtension(makeCardController());
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });
    state = pushThreads(state, [threadA]);

    expect(widgetRanges(state.field(anchorField).deco, 10)).toEqual([]);

    state = state.update({ effects: setParleyInlineThread.of("thr_a") }).state;
    const data = state.field(anchorField);
    expect(data.openInlineThreadId).toBe("thr_a");
    // Anchor ends mid-line (offset 8 of 10): the card goes after the whole line.
    expect(widgetRanges(data.deco, 10)).toEqual([{ from: 10, side: 1 }]);
  });

  it("places the card below the last anchored line, not mid-line", () => {
    const threadB: CommentThread = {
      ...makeThread({ id: "thr_b" }),
      anchor: {
        kind: "markdown_text",
        status: "attached",
        exact: "ef",
        current_text: "ef",
        prefix: "abc\nd",
        suffix: "\n",
        start_offset: 5,
        end_offset: 7,
        start_line: 2,
        end_line: 2,
      },
    };
    const { extension, anchorField } = makeCardExtension(makeCardController());
    let state = EditorState.create({ doc: "abc\ndef\n", extensions: [extension] });
    state = pushThreads(state, [threadB]);
    state = state.update({ effects: setParleyInlineThread.of("thr_b") }).state;

    // Anchor spans offsets 5..7 inside line 2; Line.to is the trailing-newline
    // position (7), so the widget sits just before it -> its own line below "def".
    expect(widgetRanges(state.field(anchorField).deco, 8)).toEqual([{ from: 7, side: 1 }]);
  });

  it("removes the card widget when closed", () => {
    const { extension, anchorField } = makeCardExtension(makeCardController());
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });
    state = pushThreads(state, [threadA]);
    state = state.update({ effects: setParleyInlineThread.of("thr_a") }).state;

    state = state.update({ effects: setParleyInlineThread.of(null) }).state;
    const data = state.field(anchorField);
    expect(data.openInlineThreadId).toBeNull();
    expect(widgetRanges(data.deco, 10)).toEqual([]);
  });

  it("clears a stale open id when the thread set no longer contains the thread", () => {
    const { extension, anchorField } = makeCardExtension(makeCardController());
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });
    state = pushThreads(state, [threadA]);
    state = state.update({ effects: setParleyInlineThread.of("thr_a") }).state;

    // Store re-push without the thread (resolved or deleted).
    state = pushThreads(state, []);
    const data = state.field(anchorField);
    expect(data.openInlineThreadId).toBeNull();
    expect(widgetRanges(data.deco, 10)).toEqual([]);
  });

  it("records the open id but renders no widget without a controller (bare test editors)", () => {
    const { extension, anchorField } = makeCardExtension();
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });
    state = pushThreads(state, [threadA]);
    state = state.update({ effects: setParleyInlineThread.of("thr_a") }).state;

    const data = state.field(anchorField);
    expect(data.openInlineThreadId).toBe("thr_a");
    expect(widgetRanges(data.deco, 10)).toEqual([]);
  });
});

describe("parley CM6 pending-thread composer", () => {
  function makeComposerController(): ParleyThreadsController {
    return {
      store: null as unknown as ParleyStore,
      getPresets: () => [],
      getDefaultAutoSubmit: () => false,
      openCommentForActiveSelection: () => {},
      openFileCommentForActiveNote: () => {},
      savePendingNewThread: async () => {},
      cancelPendingNewThread: () => {},
      jumpToThread: async () => {},
      replyToThread: async () => {},
      updateComment: async () => {},
      deleteComment: async () => {},
      sendThreadBatch: async () => {},
      unsendThread: async () => {},
      resendThread: async () => {},
      acceptSuggestion: async () => {},
      rejectSuggestion: async () => {},
      setResolved: async () => {},
      reanchorToSelection: async () => {},
      deleteThread: async () => {},
      markThreadRead: async () => {},
      closeInlineThread: () => {},
      dispatchBatch: async () => {},
      refreshAllThreads: async () => {},
    };
  }

  function pushPending(
    state: EditorState,
    pendingNewThread: { filePath: string; anchor: ThreadAnchor | null; quote: string | null; location: "sidebar" | "inline" },
  ): EditorState {
    return state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [],
        selectedThreadId: null,
        pendingNewThread,
      }),
    }).state;
  }

  const anchor = {
    kind: "markdown_text" as const,
    status: "attached" as const,
    exact: "34567",
    current_text: "34567",
    prefix: "012",
    suffix: "89",
    start_offset: 3,
    end_offset: 8,
    start_line: 1,
    end_line: 1,
  };

  it("renders the composer below the anchored line for an inline pending thread", () => {
    const { extension, anchorField } = createParleyCm6Extension({
      onSelectThread: () => {},
      onAcceptSuggestion: () => {},
      onRejectSuggestion: () => {},
      onBufferChanged: () => {},
      inlineCardController: makeComposerController(),
    });
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    // No inline pending yet (sidebar-located): nothing rendered in the editor.
    state = pushPending(state, { filePath: "notes/a.md", anchor: null, quote: null, location: "sidebar" });
    expect(widgetRanges(state.field(anchorField).deco, 10)).toEqual([]);

    state = pushPending(state, { filePath: "notes/a.md", anchor, quote: "34567", location: "inline" });
    const data = state.field(anchorField);
    expect(data.pendingNewThread?.location).toBe("inline");
    // Anchor ends mid-line (offset 8 of 10): the composer goes after the whole line.
    expect(widgetRanges(data.deco, 10)).toEqual([{ from: 10, side: 1 }]);

    // Clearing the pending state removes the widget again.
    state = pushPending(state, { filePath: "notes/a.md", anchor: null, quote: null, location: "sidebar" });
    expect(state.field(anchorField).pendingNewThread?.location).toBe("sidebar");
    expect(widgetRanges(state.field(anchorField).deco, 10)).toEqual([]);
  });

  it("renders no composer for a pending thread from another file", () => {
    const { extension, anchorField } = createParleyCm6Extension({
      onSelectThread: () => {},
      onAcceptSuggestion: () => {},
      onRejectSuggestion: () => {},
      onBufferChanged: () => {},
      inlineCardController: makeComposerController(),
    });
    let state = EditorState.create({ doc: "0123456789", extensions: [extension] });

    state = pushPending(state, { filePath: "notes/other.md", anchor, quote: null, location: "inline" });

    expect(state.field(anchorField).pendingNewThread?.filePath).toBe("notes/other.md");
    expect(widgetRanges(state.field(anchorField).deco, 10)).toEqual([]);
  });
});

describe("parley CM6 selection comment tooltip", () => {
  function activeTooltips(state: EditorState): readonly Tooltip[] {
    return state
      .facet(showTooltip)
      .filter((t): t is Tooltip => t !== null);
  }

  function makeSelectionState(
    doc: string,
    selection: EditorSelection,
    options: { withCallback?: boolean; filePath?: string; pendingSameFile?: boolean } = {},
  ): EditorState {
    const { extension } = createParleyCm6Extension({
      onSelectThread: () => {},
      onAcceptSuggestion: () => {},
      onRejectSuggestion: () => {},
      onBufferChanged: () => {},
      onAddCommentFromSelection: options.withCallback === false ? undefined : () => {},
    });

    let state = EditorState.create({
      doc,
      selection,
      extensions: [EditorState.allowMultipleSelections.of(true), extension],
    });

    if (options.filePath !== undefined) {
      state = state.update({
        effects: setParleyEditorThreads.of({
          filePath: options.filePath,
          threads: [],
          selectedThreadId: null,
          pendingNewThread: options.pendingSameFile
            ? {
                filePath: options.filePath,
                anchor: null,
                quote: "abc",
                location: "inline",
              }
            : null,
        }),
      }).state;
    }

    return state;
  }

  it("returns no tooltip when selection is empty", () => {
    const state = makeSelectionState("hello world", EditorSelection.create([EditorSelection.cursor(2)]), {
      filePath: "notes/a.md",
    });
    expect(activeTooltips(state)).toEqual([]);
  });

  it("shows a tooltip above selection head for a non-empty selection on a tracked file", () => {
    const state = makeSelectionState("hello world", EditorSelection.single(0, 5), {
      filePath: "notes/a.md",
    });
    const tooltips = activeTooltips(state);
    expect(tooltips).toHaveLength(1);
    expect(tooltips[0]?.pos).toBe(5);
    expect(tooltips[0]?.end).toBe(5);
    expect(tooltips[0]?.above).toBe(true);
  });

  it("returns no tooltip for whitespace-only selections", () => {
    const state = makeSelectionState("hello   world", EditorSelection.single(5, 8), {
      filePath: "notes/a.md",
    });
    expect(activeTooltips(state)).toEqual([]);
  });

  it("returns no tooltip for multi-cursor selections", () => {
    const state = makeSelectionState(
      "hello world",
      EditorSelection.create([EditorSelection.range(0, 2), EditorSelection.range(6, 9)]),
      { filePath: "notes/a.md" },
    );
    expect(activeTooltips(state)).toEqual([]);
  });

  it("hides the tooltip while pendingNewThread is open for the file and restores on clear", () => {
    let state = makeSelectionState("hello world", EditorSelection.single(0, 5), {
      filePath: "notes/a.md",
      pendingSameFile: true,
    });
    expect(activeTooltips(state)).toEqual([]);

    state = state.update({
      effects: setParleyEditorThreads.of({
        filePath: "notes/a.md",
        threads: [],
        selectedThreadId: null,
        pendingNewThread: null,
      }),
    }).state;
    expect(activeTooltips(state)).toHaveLength(1);
  });

  it("returns no tooltip when onAddCommentFromSelection callback is omitted", () => {
    const state = makeSelectionState("hello world", EditorSelection.single(0, 5), {
      filePath: "notes/a.md",
      withCallback: false,
    });
    expect(activeTooltips(state)).toEqual([]);
  });
});
