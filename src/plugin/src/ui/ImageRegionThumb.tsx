import { imageRegionCropStyle } from "../anchors/imageRegion";
import type { ImageRegionAnchor } from "../protocol";
import type { ParleyThreadsController } from "./ThreadsSidebar";

export interface ImageRegionThumbProps {
  readonly controller: ParleyThreadsController;
  /** Vault-root-relative path of the image the region belongs to. */
  readonly filePath: string;
  readonly anchor: ImageRegionAnchor;
}

/**
 * Small CSS-cropped thumbnail of an image-region thread's source image: the
 * vault file is used as a background scaled/shifted so the anchor rect fills
 * the box (crop math in `imageRegionCropStyle`). No image decoding — just a
 * background-image URL from the vault adapter.
 */
export function ImageRegionThumb({ controller, filePath, anchor }: ImageRegionThumbProps) {
  // Sync lookup, not memoized: the vault file may appear after mount, and a
  // cached null would hide the thumbnail forever. getAbstractFileByPath is a
  // cheap map hit.
  const resourcePath = controller.resolveVaultResourcePath(filePath);
  if (resourcePath === null) {
    return null;
  }
  const style = imageRegionCropStyle(anchor);
  return (
    <span
      className="parley-image-region-thumb"
      style={{
        backgroundImage: `url(${JSON.stringify(resourcePath)})`,
        backgroundSize: style.backgroundSize,
        backgroundPosition: style.backgroundPosition,
      }}
      role="img"
      aria-label={`Image region of ${filePath}`}
    />
  );
}