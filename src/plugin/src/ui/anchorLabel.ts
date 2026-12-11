import type { ThreadAnchor } from "../protocol";

/**
 * Compact line-range or anchor label for cards and checklists (e.g. `L12–14`,
 * `L21`, `file`).
 */
export function formatAnchorRange(anchor: ThreadAnchor): string {
  if (anchor.kind === "markdown_text") {
    return anchor.end_line > anchor.start_line
      ? `L${anchor.start_line}–${anchor.end_line}`
      : `L${anchor.start_line}`;
  }
  if (anchor.kind === "file") {
    return "file";
  }
  return anchor.kind;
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
