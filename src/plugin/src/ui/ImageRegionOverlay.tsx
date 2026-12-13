import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { useStore } from "zustand";
import {
  computeNormalizedImageRegion,
  imageContentRect,
  imageRegionToClientRect,
  isRegionDragBeyondThreshold,
  isRegionDragStartPointer,
  isRegionRectVisible,
  pendingImageRegion,
  placePopoverBelowRegion,
  type Point,
  type Rect,
} from "../anchors/imageRegion";
import type { CommentThread } from "../protocol";
import { ImageRegionComposer } from "./ImageRegionComposer";
import { InlineThreadCard } from "./InlineThreadCard";
import { createRoot } from "react-dom/client";
import type { ParleyThreadsController } from "./ThreadsSidebar";

interface ImageRegionOverlayProps {
  readonly controller: ParleyThreadsController;
  /** Vault path of the raw image file whose leaf hosts this overlay. */
  readonly filePath: string;
  /** The <img> element Obsidian renders for the file (re-resolved on detach). */
  readonly imgEl: HTMLImageElement;
  /** Called when imgEl leaves the document so the plugin can re-resolve or unmount. */
  readonly onDetached: () => void;
}

/**
 * Events that must not bubble out of the open inline card, mirroring the
 * CM6 InlineThreadCardWidget isolation: mousedown/click would reach
 * Obsidian-level handlers, and keydown/beforeinput/input would reach the
 * editor behind the overlay. Stopping the bubble (without preventDefault)
 * keeps native behavior intact: textarea focus and button clicks still work.
 */
const CARD_STOP_EVENTS = ["mousedown", "click", "keydown", "beforeinput", "input"] as const;

const stopCardEvent = (event: Event): void => {
  event.stopPropagation();
};

/**
 * Overlays image-region thread rects on a raw image leaf and hosts the
 * drag-to-select interaction plus inline thread cards. The fixed container is
 * synced to the <img> element's bounding rect every animation frame
 * (zoom/pan/scroll safe); thread rects are percentage-positioned inside it,
 * so they track Obsidian's zoom without per-rect math. Selection: the image
 * view-header toggle arms plain drags, Ctrl/Cmd+drag works any time; a drag
 * past MIN_REGION_DRAG_PX opens the composer popover below the region and
 * keeps a dashed draft rect visible over the selection until the thread is
 * created or the composer is cancelled. Clicking an OPEN thread's rect
 * toggles its InlineThreadCard just below the rect (parity with text-anchor
 * inline cards); resolved threads' rects stay muted and inert. Opening the
 * composer closes any open card. Escape cancels an in-flight drag.
 */
export function ImageRegionOverlay({
  controller,
  filePath,
  imgEl,
  onDetached,
}: ImageRegionOverlayProps) {
  const summaries = useStore(controller.store, (s) => s.vaultThreadSummaries);
  const pendingNewThread = useStore(controller.store, (s) => s.pendingNewThread);
  const imageSelectionMode = useStore(controller.store, (s) => s.imageSelectionMode);
  const selectedThreadId = useStore(controller.store, (s) => s.selectedThreadId);

  const regions = useMemo(
    () =>
      summaries.filter(
        (summary) =>
          summary.file_path === filePath && summary.thread.anchor.kind === "image_region",
      ),
    [summaries, filePath],
  );

  const rootRef = useRef<HTMLDivElement>(null);
  const draftRef = useRef<HTMLDivElement>(null);
  const composerRef = useRef<HTMLDivElement>(null);
  const contentRectRef = useRef<Rect | null>(null);
  const dragRef = useRef<{ start: Point; current: Point } | null>(null);

  // Inline card for a clicked rect (parity with the CM6 inline card): one
  // open card at a time, per-leaf state, never persisted. Reset on leaf
  // switch/unmount in the drag effect's cleanup below.
  const [cardThreadId, setCardThreadId] = useState<string | null>(null);
  const cardNodeRef = useRef<HTMLDivElement | null>(null);
  const cardIdRef = useRef<string | null>(null);
  // Empty React-managed div the imperative card root mounts into (the card
  // gets its own React root; see the card mount effect below).
  const cardLayerRef = useRef<HTMLDivElement>(null);

  // The rAF positioning loop captures positionOverlays once per imgEl; keep
  // the file path fresh via ref so a reused instance never reads a stale one.
  const pathRef = useRef(filePath);
  useEffect(() => {
    pathRef.current = filePath;
  }, [filePath]);

  // Refs so stable-listener effects never read stale render state.
  const modeRef = useRef(imageSelectionMode);
  useEffect(() => {
    modeRef.current = imageSelectionMode;
  }, [imageSelectionMode]);
  const onDetachedRef = useRef(onDetached);
  useEffect(() => {
    onDetachedRef.current = onDetached;
  }, [onDetached]);

  const pendingRegion = pendingImageRegion(pendingNewThread, filePath);

  /** Summary whose rect has the open card, only while the thread is still open. */
  const openCard = useMemo(() => {
    if (cardThreadId === null) {
      return null;
    }
    const summary = regions.find((s) => s.thread.id === cardThreadId);
    return summary !== undefined && summary.thread.status === "open" ? summary : null;
  }, [regions, cardThreadId]);

  const openCardThreadId = openCard?.thread.id ?? null;

  /** Shows/hides and places the live drag rect in container-local pixels. */
  const syncDraftRect = (): void => {
    const el = draftRef.current;
    if (el === null) {
      return;
    }
    const drag = dragRef.current;
    const rect = contentRectRef.current;
    if (drag === null || rect === null) {
      el.style.display = "none";
      return;
    }
    const x1 = Math.min(Math.max(Math.min(drag.start.x, drag.current.x) - rect.left, 0), rect.width);
    const x2 = Math.min(Math.max(Math.max(drag.start.x, drag.current.x) - rect.left, 0), rect.width);
    const y1 = Math.min(Math.max(Math.min(drag.start.y, drag.current.y) - rect.top, 0), rect.height);
    const y2 = Math.min(Math.max(Math.max(drag.start.y, drag.current.y) - rect.top, 0), rect.height);
    el.style.display = "block";
    el.style.left = `${x1}px`;
    el.style.top = `${y1}px`;
    el.style.width = `${Math.max(0, x2 - x1)}px`;
    el.style.height = `${Math.max(0, y2 - y1)}px`;
  };

  /**
   * Places the container over the image CONTENT box (letterbox-corrected, so
   * percentage-positioned rects agree with the drag math), then positions the
   * open inline card and the composer popover below their regions (flipped
   * above near the viewport bottom, clamped inside the viewport). Reads the
   * store fresh so rAF ticks never act on stale closures.
   */
  const positionOverlays = (elementRect: Rect): void => {
    const content = imageContentRect(elementRect, imgEl.naturalWidth, imgEl.naturalHeight);
    contentRectRef.current = content;
    const root = rootRef.current;
    if (root !== null) {
      root.style.transform = `translate(${content.left}px, ${content.top}px)`;
      root.style.width = `${content.width}px`;
      root.style.height = `${content.height}px`;
    }
    syncDraftRect();

    // Inline card: lives inside the overlay container (already translated to
    // the image content origin), so viewport coords convert back to
    // container-local. Hidden until placed so it never flashes at 0,0.
    const cardEl = cardNodeRef.current;
    const cardId = cardIdRef.current;
    if (cardEl !== null && cardId !== null) {
      const summary = controller.store
        .getState()
        .vaultThreadSummaries.find(
          (s) => s.file_path === pathRef.current && s.thread.id === cardId,
        );
      if (
        summary !== undefined &&
        summary.thread.status === "open" &&
        summary.thread.anchor.kind === "image_region"
      ) {
        const regionRect = imageRegionToClientRect(summary.thread.anchor, content);
        const width = cardEl.offsetWidth || 340;
        const height = cardEl.offsetHeight || 220;
        const placed = placePopoverBelowRegion(
          regionRect,
          width,
          height,
          window.innerWidth,
          window.innerHeight,
        );
        cardEl.style.top = `${placed.top - content.top}px`;
        cardEl.style.left = `${placed.left - content.left}px`;
        cardEl.style.visibility = "visible";
      }
    }

    const anchorEl = composerRef.current;
    const region = pendingImageRegion(controller.store.getState().pendingNewThread, filePath);
    if (anchorEl === null || region === null) {
      return;
    }
    const regionRect = imageRegionToClientRect(region, content);
    const width = anchorEl.offsetWidth || 340;
    const height = anchorEl.offsetHeight || 220;
    const placed = placePopoverBelowRegion(
      regionRect,
      width,
      height,
      window.innerWidth,
      window.innerHeight,
    );
    anchorEl.style.top = `${placed.top}px`;
    anchorEl.style.left = `${placed.left}px`;
    anchorEl.style.visibility = "visible";
  };

  // Frame loop: keep the container glued to the <img> through zoom/pan/scroll.
  // Stops notifying once the element detaches; the plugin re-resolves.
  useEffect(() => {
    let raf = 0;
    let lastKey = "";
    let detachedNotified = false;
    const tick = (): void => {
      raf = requestAnimationFrame(tick);
      if (!imgEl.isConnected) {
        if (!detachedNotified) {
          detachedNotified = true;
          onDetachedRef.current();
        }
        return;
      }
      const rect = imgEl.getBoundingClientRect();
      const key = `${rect.left},${rect.top},${rect.width},${rect.height},${imgEl.naturalWidth}x${imgEl.naturalHeight}`;
      if (key === lastKey) {
        return;
      }
      lastKey = key;
      positionOverlays(rect);
    };
    raf = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(raf);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [imgEl]);

  // Position before paint on every render so a freshly opened composer or
  // card (or a re-resolved img) is never visible at 0,0.
  useLayoutEffect(() => {
    if (imgEl.isConnected) {
      positionOverlays(imgEl.getBoundingClientRect());
    }
  });

  // Mount the open inline card into its own React root inside the layer div,
  // mirroring the CM6 InlineThreadCardWidget: the container-level stop
  // listeners (CARD_STOP_EVENTS) must not block React's event delegation,
  // which lives on the overlay's root container — a nested root keeps
  // delegation intact while isolating Obsidian/the editor from everything
  // inside the card. Unmounts on close, resolve/delete, leaf switch, or
  // overlay unmount (effect cleanup covers all three).
  useEffect(() => {
    const layer = cardLayerRef.current;
    if (layer === null || openCardThreadId === null) {
      return;
    }
    const container = document.createElement("div");
    container.className = "parley-image-region-card";
    container.style.visibility = "hidden";
    container.setAttribute("data-parley-inline-card", openCardThreadId);
    for (const name of CARD_STOP_EVENTS) {
      container.addEventListener(name, stopCardEvent);
    }
    const root = createRoot(container);
    root.render(
      <InlineThreadCard
        filePath={filePath}
        threadId={openCardThreadId}
        controller={controller}
        onCloseRequest={() => setCardThreadId(null)}
      />,
    );
    layer.appendChild(container);
    cardNodeRef.current = container;
    cardIdRef.current = openCardThreadId;
    // Place before the browser paints the appended container. The immediate
    // call may use fallback dimensions until the card tree commits; the rAF
    // reposition (retried while uncommitted) and the per-render layout effect
    // correct it afterwards.
    if (imgEl.isConnected) {
      positionOverlays(imgEl.getBoundingClientRect());
    }
    let raf = 0;
    let tries = 0;
    const reposition = (): void => {
      if (cardNodeRef.current !== container || !imgEl.isConnected) {
        return;
      }
      positionOverlays(imgEl.getBoundingClientRect());
      if (container.offsetWidth === 0 && tries < 10) {
        tries += 1;
        raf = requestAnimationFrame(reposition);
      }
    };
    raf = requestAnimationFrame(reposition);
    return () => {
      cancelAnimationFrame(raf);
      for (const name of CARD_STOP_EVENTS) {
        container.removeEventListener(name, stopCardEvent);
      }
      root.unmount();
      container.remove();
      if (cardNodeRef.current === container) {
        cardNodeRef.current = null;
      }
      cardIdRef.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [openCardThreadId, filePath, controller, imgEl]);

  // Drag-to-select on the image: plain drag while the sidebar toggle is on,
  // Ctrl/Cmd+drag any time. Window-level move/up listeners avoid pointer
  // capture (which synthetic-event probes cannot stub reliably).
  useEffect(() => {
    const onPointerMove = (event: PointerEvent): void => {
      const drag = dragRef.current;
      if (drag === null) {
        return;
      }
      drag.current = { x: event.clientX, y: event.clientY };
      syncDraftRect();
    };
    const onPointerUp = (event: PointerEvent): void => {
      const drag = dragRef.current;
      dragRef.current = null;
      detachListeners();
      syncDraftRect();
      if (drag === null || !imgEl.isConnected) {
        return;
      }
      const end = { x: event.clientX, y: event.clientY };
      if (!isRegionDragBeyondThreshold(drag.start, end)) {
        return;
      }
      const rect = imgEl.getBoundingClientRect();
      const region = computeNormalizedImageRegion(
        imageContentRect(rect, imgEl.naturalWidth, imgEl.naturalHeight),
        drag.start,
        end,
      );
      if (region === null) {
        return;
      }
      // Opening the composer closes any open inline card: the two popovers
      // must never stack on the same leaf.
      setCardThreadId(null);
      cardIdRef.current = null;
      controller.store.getState().setPendingNewThread({
        filePath,
        anchor: { kind: "image_region", status: "attached", ...region },
        quote: null,
        location: "image",
      });
    };
    /** pointercancel = the browser took the pointer over: cancel, never complete. */
    const onPointerCancel = (): void => {
      dragRef.current = null;
      detachListeners();
      syncDraftRect();
    };
    const onKeyDownCapture = (event: KeyboardEvent): void => {
      if (event.key !== "Escape") {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      dragRef.current = null;
      detachListeners();
      syncDraftRect();
    };
    const preventNativeDrag = (event: Event): void => {
      event.preventDefault();
    };
    const detachListeners = (): void => {
      window.removeEventListener("pointermove", onPointerMove);
      window.removeEventListener("pointerup", onPointerUp);
      window.removeEventListener("pointercancel", onPointerCancel);
      window.removeEventListener("keydown", onKeyDownCapture, true);
      window.removeEventListener("dragstart", preventNativeDrag, true);
    };
    const onPointerDown = (event: PointerEvent): void => {
      if (!isRegionDragStartPointer(event) || event.target !== imgEl) {
        return;
      }
      if (!modeRef.current && !event.ctrlKey && !event.metaKey) {
        return;
      }
      event.preventDefault();
      dragRef.current = {
        start: { x: event.clientX, y: event.clientY },
        current: { x: event.clientX, y: event.clientY },
      };
      positionOverlays(imgEl.getBoundingClientRect());
      window.addEventListener("pointermove", onPointerMove);
      window.addEventListener("pointerup", onPointerUp);
      window.addEventListener("pointercancel", onPointerCancel);
      window.addEventListener("keydown", onKeyDownCapture, true);
      window.addEventListener("dragstart", preventNativeDrag, true);
    };

    imgEl.addEventListener("pointerdown", onPointerDown);
    return () => {
      imgEl.removeEventListener("pointerdown", onPointerDown);
      detachListeners();
      // The same component instance can be reused for a different imgEl /
      // filePath: drop any in-flight drag and the open inline card so no
      // phantom draft rect or card survives the switch.
      dragRef.current = null;
      setCardThreadId(null);
      cardIdRef.current = null;
      syncDraftRect();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [imgEl, controller, filePath]);

  /** Click on a region rect: toggle its inline card (parity with text anchors). */
  const handleRegionClick = (thread: CommentThread): void => {
    setCardThreadId((current) => (current === thread.id ? null : thread.id));
  };

  return (
    <>
      <div className="parley-image-overlay" ref={rootRef}>
        {regions.map((summary) => {
          const anchor = summary.thread.anchor;
          if (anchor.kind !== "image_region") {
            return null;
          }
          // Resolved regions stay hidden until the thread is selected in the
          // sidebar (reveal-on-select); when shown they stay muted and inert.
          if (!isRegionRectVisible(summary.thread, selectedThreadId)) {
            return null;
          }
          const isOpen = summary.thread.status === "open";
          const className = isOpen
            ? "parley-image-region-rect"
            : "parley-image-region-rect is-resolved";
          return (
            <div
              key={summary.thread.id}
              className={className}
              data-parley-thread-id={summary.thread.id}
              style={{
                left: `${anchor.x * 100}%`,
                top: `${anchor.y * 100}%`,
                width: `${anchor.w * 100}%`,
                height: `${anchor.h * 100}%`,
              }}
              title={isOpen ? "Open thread inline" : undefined}
              onClick={isOpen ? () => handleRegionClick(summary.thread) : undefined}
            />
          );
        })}
        <div className="parley-image-region-draft" ref={draftRef} style={{ display: "none" }} />
        {pendingRegion !== null && (
          <div
            className="parley-image-region-draft is-pending"
            style={{
              left: `${pendingRegion.x * 100}%`,
              top: `${pendingRegion.y * 100}%`,
              width: `${pendingRegion.w * 100}%`,
              height: `${pendingRegion.h * 100}%`,
            }}
          />
        )}
        {/* Empty React-managed host: the open inline card mounts into it as
            its own React root (see the card mount effect), so the container's
            event-stopping listeners never block React's own delegation. */}
        <div ref={cardLayerRef} className="parley-image-region-card-layer" />
      </div>
      {pendingRegion !== null && (
        <div
          className="parley-image-region-composer-anchor"
          ref={composerRef}
          style={{ visibility: "hidden" }}
        >
          <ImageRegionComposer
            controller={controller}
            onCancel={() => controller.cancelPendingNewThread()}
          />
        </div>
      )}
    </>
  );
}
