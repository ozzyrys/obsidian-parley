import type { MarkdownTextAnchor } from "../protocol";

export const CONTEXT_RADIUS_UTF16 = 48;

function isLeadingSurrogate(codeUnit: number): boolean {
  return codeUnit >= 0xd800 && codeUnit <= 0xdbff;
}

function isTrailingSurrogate(codeUnit: number): boolean {
  return codeUnit >= 0xdc00 && codeUnit <= 0xdfff;
}

/** Number of "\n" characters in text[0..offset). */
function lineIndexBefore(text: string, offset: number): number {
  let lines = 0;
  for (let i = 0; i < offset; i++) {
    if (text.charCodeAt(i) === 0x0a) {
      lines++;
    }
  }
  return lines;
}

/** Number of CRLF pairs whose "\r" lies strictly before `offset`. */
function crlfCountBefore(text: string, offset: number): number {
  let count = 0;
  for (let i = 0; i < offset && i + 1 < text.length; i++) {
    if (text.charCodeAt(i) === 0x0d && text.charCodeAt(i + 1) === 0x0a) {
      count++;
    }
  }
  return count;
}

/**
 * Builds a `markdown_text` anchor from an editor selection.
 *
 * `from`/`to` are UTF-16 code-unit offsets into `docText` (the raw editor
 * document, which may use CRLF). The returned anchor uses LF-normalized
 * coordinates so it matches the daemon's re-anchoring engine exactly.
 */
export function buildMarkdownAnchorFromDoc(
  docText: string,
  from: number,
  to: number,
): MarkdownTextAnchor {
  if (
    !Number.isInteger(from) ||
    !Number.isInteger(to) ||
    from < 0 ||
    to > docText.length ||
    from >= to
  ) {
    throw new Error(
      `Invalid selection [${from}, ${to}) for document of length ${docText.length}.`,
    );
  }

  const hasCrlf = docText.includes("\r\n");
  const lfText = hasCrlf ? docText.replace(/\r\n/g, "\n") : docText;
  const fromLf = hasCrlf ? from - crlfCountBefore(docText, from) : from;
  const toLf = hasCrlf ? to - crlfCountBefore(docText, to) : to;

  const exact = lfText.slice(fromLf, toLf);

  // Prefix: never split a surrogate pair at the boundary.
  let prefixStart = Math.max(0, fromLf - CONTEXT_RADIUS_UTF16);
  if (fromLf > prefixStart && isTrailingSurrogate(lfText.charCodeAt(prefixStart))) {
    prefixStart++;
  }
  const prefix = lfText.slice(prefixStart, fromLf);

  // Suffix: if the boundary would end on a leading surrogate whose partner is
  // excluded, drop the leading half too (keeps the pair whole or fully out).
  let suffixEnd = Math.min(lfText.length, toLf + CONTEXT_RADIUS_UTF16);
  if (suffixEnd < lfText.length && isLeadingSurrogate(lfText.charCodeAt(suffixEnd - 1))) {
    suffixEnd--;
  }
  const suffix = lfText.slice(toLf, suffixEnd);

  return {
    kind: "markdown_text",
    status: "attached",
    exact,
    current_text: exact,
    prefix,
    suffix,
    start_offset: fromLf,
    end_offset: toLf,
    start_line: lineIndexBefore(lfText, fromLf) + 1,
    end_line: lineIndexBefore(lfText, Math.max(fromLf, toLf - 1)) + 1,
  };
}
