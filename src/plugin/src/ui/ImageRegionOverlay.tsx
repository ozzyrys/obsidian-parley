import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { useStore } from "zustand";
import {
  computeNormalizedImageRegion,
  imageContentRect,
  imageRegionToClientRect,
  isRegionDragBeyondThreshold,
  isRegionDragStartPointer,
  pendingImageRegion,
  type Point,
  type Rect,
} from "../anchors/imageRegion";
import type { CommentThread } from "../protocol";
import { ImageRegionComposer } from "./ImageRegionComposer";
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

/** How long a clicked rect keeps its pulse highlight. */
const PULSE_MS = 650;

/**
 * Overlays image-region thread rects on a raw image leaf and hosts the
 * drag-to-select interaction. The fixed container is synced to the <img>
 * element's bounding rect every animation frame (zoom/pan/scroll safe);
 * thread rects are percentage-positioned inside it, so they track Obsidian's
 * zoom without per-rect math. Selection: the image view-header toggle arms
 * plain drags, Ctrl/Cmd+drag works any time; a drag past MIN_REGION_DRAG_PX
 * opens the composer popover below the region and keeps a dashed draft rect
 * visible over the selection until the thread is created or the composer is
 * cancelled. Escape cancels an in-flight drag.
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
  const [pulsingThreadId, setPulsingThreadId] = useState<string | null>(null);
  const pulseTimerRef = useRef<number | null>(null);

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
   * percentage-positioned rects agree with the drag math) and positions the
   * composer popover below its region (flipped above near the viewport
   * bottom, clamped inside the viewport). Reads the pending state fresh from
   * the store so rAF ticks never act on stale closures.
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

    const anchorEl = composerRef.current;
    const region = pendingImageRegion(controller.store.getState().pendingNewThread, filePath);
    if (anchorEl === null || region === null) {
      return;
    }
    const regionRect = imageRegionToClientRect(region, content);
    const width = anchorEl.offsetWidth || 340;
    const height = anchorEl.offsetHeight || 220;
    let top = regionRect.top + regionRect.height + 8;
    if (top + height > window.innerHeight - 8) {
      top = regionRect.top - height - 8;
    }
    top = Math.min(Math.max(8, top), Math.max(8, window.innerHeight - height - 8));
    const left = Math.min(
      Math.max(8, regionRect.left),
      Math.max(8, window.innerWidth - width - 8),
    );
    anchorEl.style.top = `${top}px`;
    anchorEl.style.left = `${left}px`;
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

  // Position before paint on every render so a freshly opened composer (or a
  // re-resolved img) is never visible at 0,0.
  useLayoutEffect(() => {
    if (imgEl.isConnected) {
      positionOverlays(imgEl.getBoundingClientRect());
    }
  });

  useEffect(
    () => () => {
      if (pulseTimerRef.current !== null) {
        window.clearTimeout(pulseTimerRef.current);
      }
    },
    [],
  );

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
      // filePath: drop any in-flight drag so no phantom draft rect survives
      // the switch.
      dragRef.current = null;
      syncDraftRect();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [imgEl, controller, filePath]);

  /** Click on a region rect: pulse it, expand+jump to its card via the shared helper. */
  const handleRegionClick = (thread: CommentThread): void => {
    if (pulseTimerRef.current !== null) {
      window.clearTimeout(pulseTimerRef.current);
    }
    setPulsingThreadId(thread.id);
    pulseTimerRef.current = window.setTimeout(() => {
      pulseTimerRef.current = null;
      setPulsingThreadId((current) => (current === thread.id ? null : current));
    }, PULSE_MS);
    void controller.jumpToThread(filePath, thread);
    requestAnimationFrame(() => {
      document
        .querySelector(`[data-thread-id="${CSS.escape(thread.id)}"]`)
        ?.scrollIntoView({ block: "nearest" });
    });
  };

  return (
    <>
      <div className="parley-image-overlay" ref={rootRef}>
        {regions.map((summary) => {
          const anchor = summary.thread.anchor;
          if (anchor.kind !== "image_region") {
            return null;
          }
          const className = [
            "parley-image-region-rect",
            summary.thread.status === "resolved" ? "is-resolved" : "",
            pulsingThreadId === summary.thread.id ? "is-pulsing" : "",
          ]
            .filter(Boolean)
            .join(" ");
          return (
            <div
              key={summary.thread.id}
              className={className}
              style={{
                left: `${anchor.x * 100}%`,
                top: `${anchor.y * 100}%`,
                width: `${anchor.w * 100}%`,
                height: `${anchor.h * 100}%`,
              }}
              title="Open thread in sidebar"
              onClick={() => handleRegionClick(summary.thread)}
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