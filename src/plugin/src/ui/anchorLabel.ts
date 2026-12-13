import type { ThreadAnchor } from "../protocol";

/**
 * Compact line-range or anchor label for cards and checklists (e.g. `L12–14`,
 * `L21`, `image`, `file`).
 */
export function formatAnchorRange(anchor: ThreadAnchor): string {
  if (anchor.kind === "markdown_text") {
    return anchor.end_line > anchor.start_line
      ? `L${anchor.start_line}–${anchor.end_line}`
      : `L${anchor.start_line}`;
  }
  if (anchor.kind === "image_region") {
    return "image";
  }
  if (anchor.kind === "file") {
    return "file";
  }
  return anchor.kind;
}

/**
 * Compact display path for file-note threads: the last two path segments
 * (e.g. `04-narrative/README.md`), or the bare file name for files at the
 * vault root. Accepts both `/` and `\` separators.
 */
export function shortFilePath(filePath: string): string {
  const parts = filePath.split(/[\\/]/).filter((part) => part.length > 0);
  if (parts.length <= 1) {
    return filePath;
  }
  return parts.slice(-2).join("/");
}

/**
 * True when a markdown text anchor has drifted or become orphaned after edits.
 */
export function isAnchorUnhealthy(anchor: ThreadAnchor): boolean {
  return (
    anchor.kind === "markdown_text" &&
    (anchor.status === "drifted" || anchor.status === "orphaned")
  );
}
