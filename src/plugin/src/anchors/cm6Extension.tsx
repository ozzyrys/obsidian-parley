import {
  StateEffect,
  StateField,
  type EditorState,
  type Extension,
  type Range,
} from "@codemirror/state";
import {
  Decoration,
  EditorView,
  showTooltip,
  ViewPlugin,
  WidgetType,
  type DecorationSet,
  type Tooltip,
  type ViewUpdate,
} from "@codemirror/view";
import { editorInfoField } from "obsidian";
import { createRoot, type Root } from "react-dom/client";
import type { CommentThread, DiffSpan, MarkdownTextAnchor } from "../protocol";
import type { PendingNewThread } from "../state/store";
import { InlineThreadCard } from "../ui/InlineThreadCard";
import { NewThreadComposer } from "../ui/NewThreadComposer";
import type { ParleyThreadsController } from "../ui/ThreadsSidebar";
import {
  alignDiffSpansToDocSlice,
  horizontalWhitespaceEquals,
  resolveInlineSuggestionSpans,
} from "../ui/diffSpans";

export interface ParleyCm6Callbacks {
  onSelectThread(threadId: string): void;
  onAcceptSuggestion(filePath: string, thread: CommentThread): void;
  onRejectSuggestion(filePath: string, thread: CommentThread): void;
  onBufferChanged(filePath: string, docText: string): void;
  /** Opens a new inline comment composer for the given editor range. */
  onAddCommentFromSelection?(
    filePath: string,
    docText: string,
    from: number,
    to: number,
  ): void;
  /** Host controller for the inline thread card; optional so bare test editors can omit it. */
  inlineCardController?: ParleyThreadsController;
  /** Obsidian core fields are absent in bare test editors; optional by design. */
  onEditorAttached?(filePath: string | null, cm6View: EditorView): void;
  onEditorDetached?(filePath: string | null, cm6View: EditorView): void;
}

export interface ParleyEditorThreadsPayload {
  readonly filePath: string;
  readonly threads: readonly CommentThread[];
  readonly selectedThreadId: string | null;
  /** Optional so pre-existing push sites (and test fixtures) keep working. */
  readonly pendingNewThread?: PendingNewThread | null;
}

/** Pushes the thread set for one editor (replaces all previous mappings). */
export const setParleyEditorThreads = StateEffect.define<ParleyEditorThreadsPayload>();

/** Opens (threadId) or closes (null) the inline thread card for one editor. */
export const setParleyInlineThread = StateEffect.define<string | null>();

interface MappedThreadSpan {
  readonly thread: CommentThread;
  readonly from: number;
  readonly to: number;
}

export interface ParleyFieldData {
  readonly filePath: string | null;
  readonly selectedThreadId: string | null;
  /** Thread whose card is expanded inline in the document flow (at most one per view). */
  readonly openInlineThreadId: string | null;
  /** Pending (not yet created) thread for this file, or null. */
  readonly pendingNewThread: PendingNewThread | null;
  readonly items: readonly MappedThreadSpan[];
  readonly deco: DecorationSet;
}

const BUFFER_CHANGE_DEBOUNCE_MS = 400;

function isMarkdownTextAnchor(anchor: CommentThread["anchor"]): anchor is MarkdownTextAnchor {
  return anchor.kind === "markdown_text";
}

function createSuggestSvg(width = 13, height = 13): SVGSVGElement {
  const svgNs = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(svgNs, "svg");
  svg.setAttribute("width", String(width));
  svg.setAttribute("height", String(height));
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("fill", "none");
  svg.setAttribute("stroke", "currentColor");
  svg.setAttribute("stroke-width", "2");
  svg.setAttribute("stroke-linecap", "round");
  svg.setAttribute("stroke-linejoin", "round");
  svg.setAttribute("aria-hidden", "true");
  return svg;
}

function createCheckIconSvg(): SVGSVGElement {
  const svg = createSuggestSvg();
  const poly = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
  poly.setAttribute("points", "20 6 9 17 4 12");
  svg.appendChild(poly);
  return svg;
}

function createCloseIconSvg(): SVGSVGElement {
  const svg = createSuggestSvg();
  const ns = "http://www.w3.org/2000/svg";
  const l1 = document.createElementNS(ns, "line");
  l1.setAttribute("x1", "18");
  l1.setAttribute("y1", "6");
  l1.setAttribute("x2", "6");
  l1.setAttribute("y2", "18");
  svg.appendChild(l1);
  const l2 = document.createElementNS(ns, "line");
  l2.setAttribute("x1", "6");
  l2.setAttribute("y1", "6");
  l2.setAttribute("x2", "18");
  l2.setAttribute("y2", "18");
  svg.appendChild(l2);
  return svg;
}

function createThreadBubbleIconSvg(): SVGSVGElement {
  const svg = createSuggestSvg();
  const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
  path.setAttribute("d", "M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z");
  svg.appendChild(path);
  return svg;
}

/**
 * Renders a single inserted diff span inline inside the document text flow,
 * keeping raw textContent so markdown syntax stays literal and safe.
 */
class InlineSuggestionInsertWidget extends WidgetType {
  constructor(
    private readonly threadId: string,
    private readonly suggestionId: string,
    private readonly text: string,
  ) {
    super();
  }

  override get lineBreaks(): number {
    let breaks = 0;
    for (let i = 0; i < this.text.length; i++) {
      if (this.text.charCodeAt(i) === 10) {
        breaks++;
      }
    }
    return breaks;
  }

  eq(other: InlineSuggestionInsertWidget): boolean {
    return (
      other.threadId === this.threadId &&
      other.suggestionId === this.suggestionId &&
      other.text === this.text
    );
  }

  toDOM(): HTMLElement {
    if (this.text.trim().length === 0) {
      const root = document.createElement("span");
      root.className = "parley-cm-suggest-insert";
      root.setAttribute("data-parley-thread-id", this.threadId);
      root.appendChild(document.createTextNode(this.text));
      return root;
    }

    const createInsertPill = (content: string): HTMLSpanElement => {
      const pill = document.createElement("span");
      pill.className = "parley-cm-suggest-insert";
      pill.setAttribute("data-parley-thread-id", this.threadId);
      const prefix = document.createElement("span");
      prefix.className = "parley-cm-suggest-prefix";
      prefix.setAttribute("aria-hidden", "true");
      prefix.textContent = "+ ";
      pill.appendChild(prefix);
      pill.appendChild(document.createTextNode(content));
      return pill;
    };

    const leadMatch = /^([\r\n]+)([\s\S]*)$/.exec(this.text);
    if (leadMatch) {
      const wrapper = document.createElement("span");
      wrapper.setAttribute("data-parley-thread-id", this.threadId);
      wrapper.appendChild(document.createTextNode(leadMatch[1]!));
      wrapper.appendChild(createInsertPill(leadMatch[2]!));
      return wrapper;
    }

    return createInsertPill(this.text);
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/**
 * Renders compact inline Accept / Reject / Thread buttons after the anchored
 * suggestion range so each button flows and wraps naturally with the text.
 */
class InlineSuggestionActionsWidget extends WidgetType {
  constructor(
    private readonly thread: CommentThread,
    private readonly filePath: string,
    private readonly callbacks: ParleyCm6Callbacks,
  ) {
    super();
  }

  eq(other: InlineSuggestionActionsWidget): boolean {
    return (
      other.thread.id === this.thread.id &&
      other.thread.updated_at === this.thread.updated_at &&
      other.filePath === this.filePath
    );
  }

  toDOM(view: EditorView): HTMLElement {
    const actions = document.createElement("span");
    actions.className = "parley-inline-suggestion-actions";
    actions.setAttribute("data-parley-thread-id", this.thread.id);

    const buttonDefs: ReadonlyArray<
      readonly [string, string, () => SVGSVGElement, () => void]
    > = [
      [
        "Accept",
        "parley-btn-accept",
        createCheckIconSvg,
        () => this.callbacks.onAcceptSuggestion(this.filePath, this.thread),
      ],
      [
        "Reject",
        "parley-btn-reject",
        createCloseIconSvg,
        () => this.callbacks.onRejectSuggestion(this.filePath, this.thread),
      ],
      [
        "Thread",
        "parley-btn-thread",
        createThreadBubbleIconSvg,
        () => {
          this.callbacks.onSelectThread(this.thread.id);
          view.dispatch({ effects: setParleyInlineThread.of(this.thread.id) });
        },
      ],
    ];

    buttonDefs.forEach(([label, className, makeIcon, onClick], index) => {
      if (index > 0) {
        actions.appendChild(document.createElement("wbr"));
      }
      const button = document.createElement("button");
      button.type = "button";
      button.className = `parley-suggest-action-btn ${className}`;
      button.appendChild(makeIcon());
      button.appendChild(document.createTextNode(label));
      button.addEventListener("mousedown", (event) => {
        event.preventDefault();
        event.stopPropagation();
      });
      button.addEventListener("click", (event) => {
        event.stopPropagation();
        onClick();
      });
      actions.appendChild(button);
    });

    return actions;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/**
 * Block widget rendering the full thread card in the document flow at the
 * anchor start. Content is a React tree (ThreadCard) that subscribes to the
 * store itself, so eq() only needs the thread id: data changes re-render
 * inside the existing DOM instead of forcing CM6 to rebuild it.
 */
class InlineThreadCardWidget extends WidgetType {
  readonly isBlock = true;

  private reactRoot: Root | null = null;

  constructor(
    private readonly threadId: string,
    private readonly filePath: string,
    private readonly controller: ParleyThreadsController,
  ) {
    super();
  }

  eq(other: InlineThreadCardWidget): boolean {
    return other.threadId === this.threadId;
  }

  toDOM(): HTMLElement {
    const container = document.createElement("div");
    container.className = "parley-inline-thread-card";
    container.setAttribute("data-parley-inline-card", this.threadId);

    // Keep pointer and keyboard events inside the card from reaching CM6/Obsidian
    // handlers. mousedown/click would move the editor cursor (and CM6's
    // preventDefault on mousedown stops the reply textarea from ever taking
    // focus); keydown/beforeinput/input pass CM6's eventBelongsToEditor check,
    // so typing in a card textarea would also edit the note at the cursor.
    // Stopping the bubble (without preventDefault) leaves native behavior
    // intact: textareas still get focused on mousedown, and button click
    // listeners on descendants fire before this container-level handler runs.
    const stop = (event: Event): void => event.stopPropagation();
    container.addEventListener("mousedown", stop);
    container.addEventListener("click", stop);
    container.addEventListener("keydown", stop);
    container.addEventListener("beforeinput", stop);
    container.addEventListener("input", stop);

    // One React root for the whole card chrome (header + body). The header's
    // resolve/delete/close buttons need live thread status, so they render in
    // React rather than plain DOM.
    this.reactRoot = createRoot(container);
    this.reactRoot.render(
      <InlineThreadCard filePath={this.filePath} threadId={this.threadId} controller={this.controller} />,
    );

    return container;
  }

  destroy(): void {
    this.reactRoot?.unmount();
    this.reactRoot = null;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

/**
 * Block widget rendering the pre-creation composer in the document flow, on
 * its own line below the anchor. Mirrors InlineThreadCardWidget: one React
 * root and container-level event stopping so typing never reaches the editor.
 * eq() compares the pending object by reference: re-pushes carry the same
 * store instance, so the DOM (and any typed text) survives decoration
 * rebuilds; a new trigger installs a fresh object and forces a rebuild.
 */
class NewThreadComposerWidget extends WidgetType {
  readonly isBlock = true;

  private reactRoot: Root | null = null;

  constructor(
    private readonly pending: PendingNewThread,
    private readonly controller: ParleyThreadsController,
  ) {
    super();
  }

  eq(other: NewThreadComposerWidget): boolean {
    return other.pending === this.pending;
  }

  toDOM(): HTMLElement {
    const container = document.createElement("div");

    // Same event isolation as InlineThreadCardWidget: mousedown/click would
    // move the editor cursor, and keydown/beforeinput/input pass CM6's
    // eventBelongsToEditor check, so typing in the composer textarea would
    // also edit the note at the cursor. Stopping the bubble (without
    // preventDefault) leaves native focus and button clicks intact.
    const stop = (event: Event): void => event.stopPropagation();
    container.addEventListener("mousedown", stop);
    container.addEventListener("click", stop);
    container.addEventListener("keydown", stop);
    container.addEventListener("beforeinput", stop);
    container.addEventListener("input", stop);

    this.reactRoot = createRoot(container);
    this.reactRoot.render(
      // Inline host: the anchored text sits directly above in the editor, so the
      // composer does not repeat the quote (the sidebar card keeps it for context).
      <NewThreadComposer
        quote={null}
        onSave={(body) => this.controller.savePendingNewThread(body)}
        onCancel={() => this.controller.cancelPendingNewThread()}
      />,
    );

    return container;
  }

  destroy(): void {
    this.reactRoot?.unmount();
    this.reactRoot = null;
  }

  ignoreEvent(): boolean {
    return false;
  }
}

function buildItems(payload: ParleyEditorThreadsPayload, state: EditorState): readonly MappedThreadSpan[] {
  const docLength = state.doc.length;
  const items: MappedThreadSpan[] = [];

  for (const thread of payload.threads) {
    if (
      !isMarkdownTextAnchor(thread.anchor) ||
      thread.anchor.status === "orphaned" ||
      thread.status !== "open"
    ) {
      continue;
    }

    const from = Math.min(Math.max(0, thread.anchor.start_offset), docLength);
    const to = Math.min(Math.max(from, thread.anchor.end_offset), docLength);

    if (from < to) {
      items.push({ thread, from, to });
    }
  }

  return items;
}

function buildDecorationSet(
  state: EditorState,
  data: ParleyFieldData,
  callbacks: ParleyCm6Callbacks,
): DecorationSet {
  const decorations: Range<Decoration>[] = [];

  for (const item of data.items) {
    const drifted = item.thread.anchor.status === "drifted";
    const classes = [drifted ? "parley-cm-anchor-drifted" : "parley-cm-anchor-attached"];

    if (data.selectedThreadId !== null && item.thread.id === data.selectedThreadId) {
      classes.push("parley-cm-anchor-selected");
    }

    decorations.push(
      Decoration.mark({
        class: classes.join(" "),
        attributes: { "data-parley-thread-id": item.thread.id },
      }).range(item.from, item.to),
    );

    // MIN-PLG-8: only render the delete-mark + inline Accept/Reject widget when
    // the mapped slice matches the suggestion's old_text (verbatim or up to
    // horizontal-whitespace table-padding differences). A drifted or clamped
    // anchor with modified words still suppresses the suggestion widget.
    const suggestion = item.thread.suggestion;
    if (suggestion?.status === "pending") {
      const slice = state.sliceDoc(item.from, item.to);
      let spans: DiffSpan[] | null = null;
      if (slice === suggestion.old_text) {
        spans = resolveInlineSuggestionSpans(suggestion);
      } else if (horizontalWhitespaceEquals(slice, suggestion.old_text)) {
        spans = alignDiffSpansToDocSlice(resolveInlineSuggestionSpans(suggestion), slice);
      }

      if (spans !== null) {
        let pos = item.from;

        for (const span of spans) {
          if (span.kind === "equal") {
            pos += span.text.length;
          } else if (span.kind === "delete") {
            if (span.text.length > 0) {
              decorations.push(
                Decoration.mark({
                  class: "parley-cm-suggest-del",
                  attributes: { "data-parley-thread-id": item.thread.id },
                }).range(pos, pos + span.text.length),
              );
              pos += span.text.length;
            }
          } else if (span.kind === "insert") {
            if (span.text.length > 0) {
              decorations.push(
                Decoration.widget({
                  widget: new InlineSuggestionInsertWidget(item.thread.id, suggestion.id, span.text),
                  side: 1,
                }).range(pos),
              );
            }
          }
        }

        decorations.push(
          Decoration.widget({
            widget: new InlineSuggestionActionsWidget(item.thread, data.filePath ?? "", callbacks),
            side: 1,
          }).range(item.to),
        );
      }
    }
  }

  const controller = callbacks.inlineCardController;
  if (controller && data.openInlineThreadId !== null) {
    const openItem = data.items.find((item) => item.thread.id === data.openInlineThreadId);
    if (openItem) {
      // Block widget after the line containing the anchor end: the card takes its
      // own line directly below the anchored text and scrolls with the document.
      const lineEnd = state.doc.lineAt(openItem.to).to;
      decorations.push(
        Decoration.widget({
          widget: new InlineThreadCardWidget(openItem.thread.id, data.filePath ?? "", controller),
          side: 1,
        }).range(lineEnd),
      );
    }
  }

  // Pending (not yet created) thread: render the composer below its anchor
  // line. Only inline-located pendings for this file — sidebar pendings live
  // in the sidebar, including as a fallback after navigating away.
  const pending = data.pendingNewThread;
  if (
    controller &&
    pending !== null &&
    pending.location === "inline" &&
    pending.anchor !== null &&
    isMarkdownTextAnchor(pending.anchor)
  ) {
    if (pending.filePath === data.filePath) {
      const docLength = state.doc.length;
      const from = Math.min(Math.max(0, pending.anchor.start_offset), docLength);
      const to = Math.min(Math.max(from, pending.anchor.end_offset), docLength);
      if (from < to) {
        // Same tint as attached threads: while the composer is open the pending
        // anchor reads as an anchored range, not plain text.
        decorations.push(
          Decoration.mark({ class: "parley-cm-anchor-attached" }).range(from, to),
        );
        // Same placement as the open thread card: its own line below the anchor.
        const lineEnd = state.doc.lineAt(to).to;
        decorations.push(
          Decoration.widget({
            widget: new NewThreadComposerWidget(pending, controller),
            side: 1,
          }).range(lineEnd),
        );
      }
    }
  }

  // sort = true: CM6 requires a sorted set and throws on overlapping ranges otherwise.
  return Decoration.set(decorations, true);
}

export interface ParleyCm6Extension {
  readonly extension: Extension;
  readonly anchorField: StateField<ParleyFieldData>;
}

export function createParleyCm6Extension(callbacks: ParleyCm6Callbacks): ParleyCm6Extension {
  const anchorField = StateField.define<ParleyFieldData>({
    create(state) {
      const data: ParleyFieldData = {
        filePath: null,
        selectedThreadId: null,
        openInlineThreadId: null,
        pendingNewThread: null,
        items: [],
        deco: Decoration.none,
      };
      return data;
    },
    update(data, tr) {
      let next = data;
      let gotNewThreads = false;
      let inlineChanged = false;

      for (const effect of tr.effects) {
        if (effect.is(setParleyEditorThreads)) {
          const payload = effect.value;
          const items = buildItems(payload, tr.state);
          next = {
            filePath: payload.filePath,
            selectedThreadId: payload.selectedThreadId,
            // Preserve the open card across store re-pushes; validated below.
            openInlineThreadId: next.openInlineThreadId,
            pendingNewThread: payload.pendingNewThread ?? null,
            items,
            deco: Decoration.none,
          };
          gotNewThreads = true;
        } else if (effect.is(setParleyInlineThread)) {
          next = { ...next, openInlineThreadId: effect.value };
          inlineChanged = true;
        }
      }

      if (!gotNewThreads && !tr.docChanged && !inlineChanged) {
        return data;
      }

      if (!gotNewThreads && tr.docChanged) {
        const mapped: MappedThreadSpan[] = [];
        for (const item of next.items) {
          const from = tr.changes.mapPos(item.from, 1);
          const to = tr.changes.mapPos(item.to, -1);
          if (from < to) {
            mapped.push({ ...item, from, to });
          }
        }
        next = { ...next, items: mapped };
      }

      // Drop the card if its thread no longer maps (resolved, deleted, or span collapsed).
      if (next.openInlineThreadId !== null && !next.items.some((item) => item.thread.id === next.openInlineThreadId)) {
        next = { ...next, openInlineThreadId: null };
      }

      next = { ...next, deco: buildDecorationSet(tr.state, next, callbacks) };
      return next;
    },
  });

  function readEditorFilePath(state: EditorState): string | null {
    try {
      return state.field(editorInfoField)?.file?.path ?? null;
    } catch {
      // Bare test editors without Obsidian's core fields.
      return null;
    }
  }

  function createCommentIconSvg(): SVGSVGElement {
    const svgNs = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(svgNs, "svg");
    svg.setAttribute("width", "15");
    svg.setAttribute("height", "15");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("fill", "none");
    svg.setAttribute("stroke", "currentColor");
    svg.setAttribute("stroke-width", "2");
    svg.setAttribute("stroke-linecap", "round");
    svg.setAttribute("stroke-linejoin", "round");
    svg.setAttribute("aria-hidden", "true");

    const bubble = document.createElementNS(svgNs, "path");
    bubble.setAttribute("d", "M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z");
    svg.appendChild(bubble);

    const plusV = document.createElementNS(svgNs, "path");
    plusV.setAttribute("d", "M12 7v6");
    svg.appendChild(plusV);

    const plusH = document.createElementNS(svgNs, "path");
    plusH.setAttribute("d", "M9 10h6");
    svg.appendChild(plusH);

    return svg;
  }

  function computeSelectionTooltip(
    state: EditorState,
    prevTooltip: Tooltip | null,
  ): Tooltip | null {
    if (!callbacks.onAddCommentFromSelection) {
      return null;
    }
    if (state.selection.ranges.length !== 1) {
      return null;
    }
    const main = state.selection.main;
    if (main.empty || main.from >= main.to) {
      return null;
    }
    if (state.sliceDoc(main.from, main.to).trim().length === 0) {
      return null;
    }
    const anchorData = state.field(anchorField);
    const filePath = readEditorFilePath(state) ?? anchorData.filePath;
    if (filePath === null) {
      return null;
    }
    if (anchorData.pendingNewThread?.filePath === filePath) {
      return null;
    }
    if (prevTooltip !== null && prevTooltip.pos === main.head && prevTooltip.end === main.to) {
      return prevTooltip;
    }
    return {
      pos: main.head,
      end: main.to,
      above: true,
      arrow: false,
      create(view) {
        const dom = document.createElement("div");
        dom.className = "parley-selection-tooltip";

        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "parley-selection-comment-btn";
        btn.setAttribute("aria-label", "Add Parley comment");
        btn.appendChild(createCommentIconSvg());

        btn.addEventListener("mousedown", (event) => {
          event.preventDefault();
          event.stopPropagation();
        });
        btn.addEventListener("click", (event) => {
          event.preventDefault();
          event.stopPropagation();
          const cur = view.state.selection.main;
          const curFilePath =
            readEditorFilePath(view.state) ?? view.state.field(anchorField).filePath;
          if (!cur.empty && curFilePath !== null) {
            callbacks.onAddCommentFromSelection?.(
              curFilePath,
              view.state.doc.toString(),
              cur.from,
              cur.to,
            );
          }
        });

        dom.appendChild(btn);
        return { dom, offset: { x: 4, y: 4 } };
      },
    };
  }

  const selectionTooltipField = StateField.define<Tooltip | null>({
    create(state) {
      return computeSelectionTooltip(state, null);
    },
    update(prev, tr) {
      if (
        !tr.docChanged &&
        !tr.selection &&
        !tr.effects.some((effect) => effect.is(setParleyEditorThreads))
      ) {
        return prev;
      }
      return computeSelectionTooltip(tr.state, prev);
    },
  });

  class ParleyInteractionValue {
    private debounceTimer: ReturnType<typeof setTimeout> | undefined;
    private alive = true;
    private currentPath: string | null;

    constructor(
      private readonly parleyCallbacks: ParleyCm6Callbacks,
      private readonly parleyAnchorField: StateField<ParleyFieldData>,
      private readonly cm6View: EditorView,
    ) {
      this.currentPath = readEditorFilePath(cm6View.state);
      parleyCallbacks.onEditorAttached?.(this.currentPath, cm6View);
    }

    update(update: ViewUpdate): void {
      if (!this.alive) {
        return;
      }

      const path = readEditorFilePath(update.state);
      if (path !== this.currentPath) {
        this.parleyCallbacks.onEditorDetached?.(this.currentPath, this.cm6View);
        this.currentPath = path;
        this.parleyCallbacks.onEditorAttached?.(path, this.cm6View);
      }

      if (!update.docChanged) {
        return;
      }

      clearTimeout(this.debounceTimer);

      const filePath = update.state.field(this.parleyAnchorField).filePath;
      this.debounceTimer = setTimeout(() => {
        this.debounceTimer = undefined;
        if (this.alive && filePath !== null) {
          this.parleyCallbacks.onBufferChanged(filePath, update.view.state.doc.toString());
        }
      }, BUFFER_CHANGE_DEBOUNCE_MS);
    }

    destroy(): void {
      this.alive = false;
      clearTimeout(this.debounceTimer);
      this.parleyCallbacks.onEditorDetached?.(this.currentPath, this.cm6View);
    }
  }

  const interaction = ViewPlugin.define(
    (view) => new ParleyInteractionValue(callbacks, anchorField, view),
    {
      eventHandlers: {
        click(event, view) {
          const target = event.target as HTMLElement | null;
          if (target?.closest?.("[data-parley-inline-card]")) {
            return false; // clicks inside the card are handled by React
          }
          const anchored = target?.closest?.("[data-parley-thread-id]");
          if (!anchored) {
            return false;
          }
          const threadId = anchored.getAttribute("data-parley-thread-id");
          if (threadId) {
            callbacks.onSelectThread(threadId);
            view.dispatch({ effects: setParleyInlineThread.of(threadId) });
          }
          return false;
        },
      },
    },
  );

  // The view only renders range decorations published on this facet;
  // the field alone is invisible to the render loop.
  const decorations = EditorView.decorations.from(anchorField, (data) => data.deco);
  const selectionTooltip = showTooltip.from(selectionTooltipField);

  return {
    extension: [anchorField, decorations, selectionTooltipField, selectionTooltip, interaction],
    anchorField,
  };
}
