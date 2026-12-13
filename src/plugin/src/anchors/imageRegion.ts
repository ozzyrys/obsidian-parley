/**
 * Pure geometry for image-region threads: image-file detection, drag →
 * normalized [0..1] anchor conversion, and the inverse placement used to put
 * overlay rects back over the image. No DOM/Obsidian imports so the math is
 * unit-testable (tests/imageRegion.test.ts).
 */

/** Raw-image extensions the selection/overlay features support (contract: raw image leaves only). */
export const IMAGE_FILE_EXTENSIONS: readonly string[] = [
  "png",
  "jpg",
  "jpeg",
  "gif",
  "webp",
  "bmp",
  "avif",
];

/** A pointer drag must travel at least this many client pixels to become a region selection. */
export const MIN_REGION_DRAG_PX = 8;

/**
 * Whether a thread's region rect renders on the image overlay: open threads
 * always; resolved threads only while their thread is the selected one
 * (reveal-on-select from the sidebar resolved section).
 */
export function isRegionRectVisible(
  thread: { readonly id: string; readonly status: string },
  selectedThreadId: string | null,
): boolean {
  return thread.status === "open" || thread.id === selectedThreadId;
}

export interface Point {
  readonly x: number;
  readonly y: number;
}

export interface Rect {
  readonly left: number;
  readonly top: number;
  readonly width: number;
  readonly height: number;
}

/** Normalized [0..1] region, matching ImageRegionAnchor's x/y/w/h fractions. */
export interface NormalizedRegion {
  readonly x: number;
  readonly y: number;
  readonly w: number;
  readonly h: number;
}

export function isImageFilePath(filePath: string): boolean {
  const dot = filePath.lastIndexOf(".");
  if (dot < 0) {
    return false;
  }
  return IMAGE_FILE_EXTENSIONS.includes(filePath.slice(dot + 1).toLowerCase());
}

function clamp01(value: number): number {
  return Math.min(1, Math.max(0, value));
}

/**
 * The <img> element box can be letterboxed relative to the visible image
 * content (object-fit: contain). Returns the content rect inside the element
 * box so normalized fractions track the image, not surrounding padding. When
 * the element box already matches the image aspect (Obsidian's image viewer
 * sizes the element to the content), this is the identity.
 */
export function imageContentRect(
  imgRect: Rect,
  naturalWidth: number,
  naturalHeight: number,
): Rect {
  if (
    naturalWidth <= 0 ||
    naturalHeight <= 0 ||
    imgRect.width <= 0 ||
    imgRect.height <= 0
  ) {
    return imgRect;
  }
  const scale = Math.min(imgRect.width / naturalWidth, imgRect.height / naturalHeight);
  const width = naturalWidth * scale;
  const height = naturalHeight * scale;
  return {
    left: imgRect.left + (imgRect.width - width) / 2,
    top: imgRect.top + (imgRect.height - height) / 2,
    width,
    height,
  };
}

/**
 * Normalizes a pointer drag (client coordinates) against the image content
 * rect into [0..1] fractions. Fractions of the content rect are invariant
 * under zoom/resize, so the resulting anchor survives both. Clamps to the
 * image bounds; returns null for degenerate (zero-area) regions.
 */
export function computeNormalizedImageRegion(
  contentRect: Rect,
  start: Point,
  end: Point,
): NormalizedRegion | null {
  if (contentRect.width <= 0 || contentRect.height <= 0) {
    return null;
  }
  const x1 = clamp01((Math.min(start.x, end.x) - contentRect.left) / contentRect.width);
  const x2 = clamp01((Math.max(start.x, end.x) - contentRect.left) / contentRect.width);
  const y1 = clamp01((Math.min(start.y, end.y) - contentRect.top) / contentRect.height);
  const y2 = clamp01((Math.max(start.y, end.y) - contentRect.top) / contentRect.height);
  const w = x2 - x1;
  const h = y2 - y1;
  if (w <= 0 || h <= 0) {
    return null;
  }
  return { x: x1, y: y1, w, h };
}

/** True once a drag has traveled far enough to count as a region selection. */
export function isRegionDragBeyondThreshold(
  start: Point,
  end: Point,
  minPx: number = MIN_REGION_DRAG_PX,
): boolean {
  return Math.hypot(end.x - start.x, end.y - start.y) >= minPx;
}

/** Delay between overlay-sync retries while an image leaf's <img> is still mounting. */
export const IMAGE_OVERLAY_RETRY_DELAY_MS = 150;

/** How many times overlay sync retries when findImageElForFile returns null. */
export const IMAGE_OVERLAY_MAX_RETRIES = 3;

/**
 * True while an image-overlay sync retry budget remains. The <img> element may
 * not be in the DOM yet when the leaf first opens (async image render), so the
 * plugin re-runs the sync a few times on short timeouts instead of giving up.
 */
export function shouldRetryImageOverlaySync(retriesUsed: number): boolean {
  return retriesUsed < IMAGE_OVERLAY_MAX_RETRIES;
}

/**
 * Only the primary pointer's left button may start a region drag: a secondary
 * touch/pen pointer (or a right/middle button) must not restart dragRef
 * mid-drag and hijack the selection.
 */
export function isRegionDragStartPointer(pointer: {
  readonly button: number;
  readonly isPrimary: boolean;
}): boolean {
  return pointer.button === 0 && pointer.isPrimary;
}

/**
 * Inverse of computeNormalizedImageRegion: client-space rect for a normalized
 * region over an image rect (used to place overlay boxes and the composer
 * popover from the current getBoundingClientRect each frame).
 */
export function imageRegionToClientRect(region: NormalizedRegion, imgRect: Rect): Rect {
  return {
    left: imgRect.left + region.x * imgRect.width,
    top: imgRect.top + region.y * imgRect.height,
    width: region.w * imgRect.width,
    height: region.h * imgRect.height,
  };
}

/**
 * Places a popover (composer or inline card) just below a region rect: below
 * it, flipped above near the viewport bottom, clamped inside the viewport
 * with an 8px margin. Returns viewport coordinates.
 */
export function placePopoverBelowRegion(
  regionRect: Rect,
  width: number,
  height: number,
  viewportWidth: number,
  viewportHeight: number,
): { top: number; left: number } {
  let top = regionRect.top + regionRect.height + 8;
  if (top + height > viewportHeight - 8) {
    top = regionRect.top - height - 8;
  }
  top = Math.min(Math.max(8, top), Math.max(8, viewportHeight - height - 8));
  const left = Math.min(
    Math.max(8, regionRect.left),
    Math.max(8, viewportWidth - width - 8),
  );
  return { top, left };
}

/** CSS background properties that crop-render a normalized region of an image. */
export interface RegionCropStyle {
  readonly backgroundSize: string;
  readonly backgroundPosition: string;
}

/**
 * Crop math for card thumbnails: scales the full image so the region fills
 * the box (`background-size: 100/w% 100/h%`) and shifts it so the region's
 * top-left sits at the box's top-left (`background-position` percentages are
 * relative to the overflow, hence x/(1-w)). Regions spanning the whole image
 * (w or h >= 1, or degenerate) fall back to `cover` at 0% 0% — the position
 * formula would divide by zero there.
 */
export function imageRegionCropStyle(region: NormalizedRegion): RegionCropStyle {
  const w = clamp01(region.w);
  const h = clamp01(region.h);
  if (w <= 0 || h <= 0 || w >= 1 || h >= 1) {
    return { backgroundSize: "cover", backgroundPosition: "0% 0%" };
  }
  const x = Math.min(clamp01(region.x), 1 - w);
  const y = Math.min(clamp01(region.y), 1 - h);
  return {
    backgroundSize: `${100 / w}% ${100 / h}%`,
    backgroundPosition: `${(x / (1 - w)) * 100}% ${(y / (1 - h)) * 100}%`,
  };
}

/**
 * The pending image-region thread for `filePath`, or null: the composer is
 * open on this image leaf while `pendingNewThread.location === "image"` with
 * an `image_region` anchor. Structurally typed so callers can pass the
 * store's `PendingNewThread` without importing it here; usable from render
 * paths and rAF callbacks alike.
 */
export function pendingImageRegion(
  pending: {
    readonly filePath: string;
    readonly location: string;
    readonly anchor: unknown;
  } | null,
  filePath: string,
): NormalizedRegion | null {
  if (pending === null || pending.location !== "image" || pending.filePath !== filePath) {
    return null;
  }
  const anchor = pending.anchor;
  if (anchor === null || typeof anchor !== "object") {
    return null;
  }
  const region = anchor as {
    readonly kind?: unknown;
    readonly x?: unknown;
    readonly y?: unknown;
    readonly w?: unknown;
    readonly h?: unknown;
  };
  if (
    region.kind !== "image_region" ||
    typeof region.x !== "number" ||
    typeof region.y !== "number" ||
    typeof region.w !== "number" ||
    typeof region.h !== "number"
  ) {
    return null;
  }
  return { x: region.x, y: region.y, w: region.w, h: region.h };
}