import { describe, expect, it } from "vitest";
import {
  computeNormalizedImageRegion,
  imageContentRect,
  imageRegionCropStyle,
  imageRegionToClientRect,
  IMAGE_OVERLAY_MAX_RETRIES,
  IMAGE_OVERLAY_RETRY_DELAY_MS,
  isImageFilePath,
  isRegionDragBeyondThreshold,
  isRegionDragStartPointer,
  MIN_REGION_DRAG_PX,
  pendingImageRegion,
  shouldRetryImageOverlaySync,
  type Rect,
} from "../src/anchors/imageRegion";
import { createParleyStore } from "../src/state/store";
import type { ImageRegionAnchor } from "../src/protocol";

const imgRect: Rect = { left: 100, top: 50, width: 400, height: 200 };

describe("isImageFilePath", () => {
  it("accepts raw image extensions case-insensitively", () => {
    for (const name of [
      "a.png",
      "b.JPG",
      "c.jpeg",
      "d.gif",
      "e.webp",
      "f.bmp",
      "g.avif",
      "dir/sub/img.PNG",
    ]) {
      expect(isImageFilePath(name)).toBe(true);
    }
  });

  it("rejects non-image paths", () => {
    for (const name of ["note.md", "image", "noext", "a.md.png.bak", "draw.excalidraw"]) {
      expect(isImageFilePath(name)).toBe(false);
    }
  });
});

describe("imageContentRect", () => {
  it("is the identity when the element box matches the image aspect", () => {
    expect(imageContentRect(imgRect, 800, 400)).toEqual(imgRect);
  });

  it("centers letterboxed content (contain fit)", () => {
    // 400x200 box with an 800x800 image → 200x200 content, centered horizontally.
    expect(imageContentRect(imgRect, 800, 800)).toEqual({
      left: 200,
      top: 50,
      width: 200,
      height: 200,
    });
  });

  it("passes the rect through when the natural size is unknown", () => {
    expect(imageContentRect(imgRect, 0, 0)).toEqual(imgRect);
  });
});

describe("computeNormalizedImageRegion", () => {
  it("normalizes a drag to fractions of the content rect", () => {
    expect(
      computeNormalizedImageRegion(imgRect, { x: 200, y: 100 }, { x: 300, y: 150 }),
    ).toEqual({ x: 0.25, y: 0.25, w: 0.25, h: 0.25 });
  });

  it("normalizes reversed drags (end before start)", () => {
    expect(
      computeNormalizedImageRegion(imgRect, { x: 300, y: 150 }, { x: 200, y: 100 }),
    ).toEqual({ x: 0.25, y: 0.25, w: 0.25, h: 0.25 });
  });

  it("clamps drags that leave the image", () => {
    expect(
      computeNormalizedImageRegion(imgRect, { x: 0, y: 0 }, { x: 900, y: 900 }),
    ).toEqual({ x: 0, y: 0, w: 1, h: 1 });
  });

  it("returns null for zero-area drags and degenerate rects", () => {
    expect(
      computeNormalizedImageRegion(imgRect, { x: 200, y: 100 }, { x: 200, y: 150 }),
    ).toBeNull();
    expect(
      computeNormalizedImageRegion(
        { left: 0, top: 0, width: 0, height: 100 },
        { x: 0, y: 0 },
        { x: 10, y: 10 },
      ),
    ).toBeNull();
  });
});

describe("isRegionDragBeyondThreshold", () => {
  it("requires the minimum travel distance", () => {
    expect(isRegionDragBeyondThreshold({ x: 0, y: 0 }, { x: 5, y: 5 })).toBe(false);
    expect(
      isRegionDragBeyondThreshold({ x: 0, y: 0 }, { x: MIN_REGION_DRAG_PX, y: 0 }),
    ).toBe(true);
    // Diagonal 6,6 → hypot ≈ 8.49 ≥ 8.
    expect(isRegionDragBeyondThreshold({ x: 0, y: 0 }, { x: 6, y: 6 })).toBe(true);
  });
});

describe("imageRegionToClientRect", () => {
  it("places a normalized region over the image rect", () => {
    expect(
      imageRegionToClientRect({ x: 0.25, y: 0.5, w: 0.5, h: 0.25 }, imgRect),
    ).toEqual({ left: 200, top: 150, width: 200, height: 50 });
  });

  it("round-trips with computeNormalizedImageRegion", () => {
    const start = { x: 150, y: 80 };
    const end = { x: 420, y: 210 };
    const region = computeNormalizedImageRegion(imgRect, start, end);
    expect(region).not.toBeNull();
    const client = imageRegionToClientRect(region!, imgRect);
    expect(client.left).toBeCloseTo(start.x);
    expect(client.top).toBeCloseTo(start.y);
    expect(client.width).toBeCloseTo(end.x - start.x);
    expect(client.height).toBeCloseTo(end.y - start.y);
  });
});

describe("imageRegionCropStyle", () => {
  /** Parses a "A% B%" pair into two numbers (strict indexed access safe). */
  const parsePctPair = (value: string): [number, number] => {
    const parts = value.split(" ");
    return [Number(parts[0]?.replace("%", "")), Number(parts[1]?.replace("%", ""))];
  };

  it("scales and shifts so the region fills the box", () => {
    const style = imageRegionCropStyle({ x: 0.25, y: 0.5, w: 0.5, h: 0.25 });
    const [sizeW, sizeH] = parsePctPair(style.backgroundSize);
    const [posX, posY] = parsePctPair(style.backgroundPosition);
    expect(sizeW).toBeCloseTo(200);
    expect(sizeH).toBeCloseTo(400);
    expect(posX).toBeCloseTo(50);
    expect(posY).toBeCloseTo(66.667, 2);
  });

  it("maps the region corners onto the box corners (CSS percentage semantics)", () => {
    const region = { x: 0.2, y: 0.3, w: 0.45, h: 0.6 };
    const style = imageRegionCropStyle(region);
    const box = { width: 40, height: 28 };
    const [sizeW, sizeH] = parsePctPair(style.backgroundSize);
    const [posX, posY] = parsePctPair(style.backgroundPosition);
    const scaled = { width: (box.width * sizeW) / 100, height: (box.height * sizeH) / 100 };
    // CSS background-position p% offsets the image by p% of (box - scaled image).
    const offsetX = (posX / 100) * (box.width - scaled.width);
    const offsetY = (posY / 100) * (box.height - scaled.height);
    const mapX = (nx: number) => offsetX + nx * scaled.width;
    const mapY = (ny: number) => offsetY + ny * scaled.height;
    expect(mapX(region.x)).toBeCloseTo(0);
    expect(mapY(region.y)).toBeCloseTo(0);
    expect(mapX(region.x + region.w)).toBeCloseTo(box.width);
    expect(mapY(region.y + region.h)).toBeCloseTo(box.height);
  });

  it("falls back to cover for full-image or degenerate regions", () => {
    for (const region of [
      { x: 0, y: 0, w: 1, h: 1 },
      { x: 0.1, y: 0.1, w: 1, h: 0.5 },
      { x: 0.1, y: 0.1, w: 0.5, h: 1 },
      { x: 0.1, y: 0.1, w: 0, h: 0.5 },
      { x: 0, y: 0, w: -0.2, h: 0.5 },
    ]) {
      expect(imageRegionCropStyle(region)).toEqual({
        backgroundSize: "cover",
        backgroundPosition: "0% 0%",
      });
    }
  });

  it("clamps an overflowing region so the crop stays inside the image", () => {
    const style = imageRegionCropStyle({ x: 0.8, y: 0.9, w: 0.4, h: 0.3 });
    const [posX, posY] = parsePctPair(style.backgroundPosition);
    expect(posX).toBeCloseTo(100);
    expect(posY).toBeCloseTo(100);
  });
});

describe("image selection store state", () => {
  it("defaults imageSelectionMode off and toggles transiently", () => {
    const store = createParleyStore();
    expect(store.getState().imageSelectionMode).toBe(false);
    store.getState().setImageSelectionMode(true);
    expect(store.getState().imageSelectionMode).toBe(true);
    store.getState().setImageSelectionMode(false);
    expect(store.getState().imageSelectionMode).toBe(false);
  });

  it("carries an image-region pending composer state", () => {
    const store = createParleyStore();
    const anchor: ImageRegionAnchor = {
      kind: "image_region",
      status: "attached",
      x: 0.1,
      y: 0.2,
      w: 0.3,
      h: 0.4,
    };
    store
      .getState()
      .setPendingNewThread({ filePath: "img/a.png", anchor, quote: null, location: "image" });
    const pending = store.getState().pendingNewThread;
    expect(pending?.location).toBe("image");
    expect(pending?.anchor).toEqual(anchor);
  });
});

describe("overlay sync retry budget", () => {
  it("allows exactly IMAGE_OVERLAY_MAX_RETRIES retries", () => {
    for (let attempt = 0; attempt < IMAGE_OVERLAY_MAX_RETRIES; attempt += 1) {
      expect(shouldRetryImageOverlaySync(attempt)).toBe(true);
    }
    expect(shouldRetryImageOverlaySync(IMAGE_OVERLAY_MAX_RETRIES)).toBe(false);
    expect(shouldRetryImageOverlaySync(IMAGE_OVERLAY_MAX_RETRIES + 5)).toBe(false);
  });

  it("uses a short delay constant", () => {
    expect(IMAGE_OVERLAY_RETRY_DELAY_MS).toBeGreaterThan(0);
    expect(IMAGE_OVERLAY_RETRY_DELAY_MS).toBeLessThanOrEqual(500);
  });
});

describe("isRegionDragStartPointer", () => {
  it("accepts only the primary pointer's left button", () => {
    expect(isRegionDragStartPointer({ button: 0, isPrimary: true })).toBe(true);
  });

  it("rejects secondary touch/pen pointers mid-drag", () => {
    expect(isRegionDragStartPointer({ button: 0, isPrimary: false })).toBe(false);
  });

  it("rejects non-left buttons", () => {
    expect(isRegionDragStartPointer({ button: 2, isPrimary: true })).toBe(false);
    expect(isRegionDragStartPointer({ button: 1, isPrimary: true })).toBe(false);
  });
});

describe("pendingImageRegion", () => {
  const pending = {
    filePath: "images/probe.png",
    location: "image" as const,
    anchor: { kind: "image_region", status: "attached", x: 0.2, y: 0.25, w: 0.5, h: 0.35 },
  };

  it("returns the region for a matching pending image thread", () => {
    expect(pendingImageRegion(pending, "images/probe.png")).toEqual({
      x: 0.2,
      y: 0.25,
      w: 0.5,
      h: 0.35,
    });
  });

  it("returns null when nothing is pending", () => {
    expect(pendingImageRegion(null, "images/probe.png")).toBeNull();
  });

  it("rejects pending threads for other files", () => {
    expect(pendingImageRegion(pending, "images/other.png")).toBeNull();
  });

  it("rejects sidebar/inline pending threads even on the same file", () => {
    expect(
      pendingImageRegion({ ...pending, location: "sidebar" }, "images/probe.png"),
    ).toBeNull();
    expect(pendingImageRegion({ ...pending, location: "inline" }, "images/probe.png")).toBeNull();
  });

  it("rejects null or markdown anchors", () => {
    expect(pendingImageRegion({ ...pending, anchor: null }, "images/probe.png")).toBeNull();
    expect(
      pendingImageRegion(
        { ...pending, anchor: { kind: "markdown_text", lines: [[1, 2]] } },
        "images/probe.png",
      ),
    ).toBeNull();
  });

  it("rejects image_region anchors with non-numeric coordinates", () => {
    expect(
      pendingImageRegion(
        { ...pending, anchor: { kind: "image_region", status: "attached", x: "0.2", y: 0, w: 1, h: 1 } },
        "images/probe.png",
      ),
    ).toBeNull();
  });
});