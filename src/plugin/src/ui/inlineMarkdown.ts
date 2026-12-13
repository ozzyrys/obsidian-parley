/**
 * Minimal markdown for thread message bodies (decision 2026-11-13, docs/progress/09 §2;
 * block-level extension same day). Applied to agent AND user messages alike — the renderer
 * is role-agnostic by construction.
 *
 * Block level: `#`–`######` headings, `- `/`* ` bullet lists, `N. ` numbered lists, and
 * GFM-style pipe tables (header row + `:---:` delimiter row required; alignment from the
 * delimiter; `\|` escapes inside cells; short/long body rows padded/truncated to the
 * header column count) — consecutive matching lines group into one element.
 * Inline level: `code spans`, **bold**, __bold__, *italic*, _italic_, [text](url) with
 * http(s)/mailto URLs only.
 *
 * Security: everything is HTML-escaped before any tag is emitted, so message output can
 * never inject raw HTML (XSS-safe without a sanitizer). Fenced code blocks are unsupported;
 * backticks pair within one line only (unpaired ones stay literal), so multi-line `code`
 * spans degrade to literal text rather than breaking list/heading structure. Code spans are
 * parked in sentinels before the emphasis passes run, so emphasis can span them (**bold with
 * `code` inside**) while code content stays verbatim. Input line endings are normalized
 * (CRLF/CR → LF) before block detection; indented bullets and `N)`-style items stay literal
 * (minimal subset).
 */

const HTML_ESCAPE: Readonly<Record<string, string>> = {
  "&": "&amp;",
  "<": "&lt;",
  ">": "&gt;",
  '"': "&quot;",
  "'": "&#39;",
};

function escapeHtml(text: string): string {
  return text.replace(/[&<>"']/g, (ch) => HTML_ESCAPE[ch] ?? ch);
}

const SAFE_URL = /^(https?:\/\/|mailto:|vault:)/i;
const LINK_RE = /\[([^\]\n]+)\]\(([^()\s]+)\)/g;

// Private-use-area sentinels: inert to the emphasis passes (no * or _), unique per link.
const PLACEHOLDER = (index: number) => `\uE000L${index}\uE000`;
// Code-span sentinels (\uE001 range, neutralized on input): inert to emphasis, so bold/italic
// can span across code spans without fragmenting on backticks.
const CODE_PLACEHOLDER = (index: number) => `\uE001C${index}\uE001`;

const HEADING_RE = /^(#{1,6})\s+(.*)$/;
const BULLET_RE = /^[-*]\s+(.*)$/;
const NUMBERED_RE = /^\d+\.\s+(.*)$/;

// Pipe-table delimiter cells: one or more dashes with optional alignment colons.
const TABLE_DELIM_CELL_RE = /^:?-+:?$/;

/** Render a message body to safe HTML using the supported block + inline subset. */
export function renderInlineMarkdown(source: string): string {
  // Line-first: block structure is detected per line, then each content piece goes through
  // the inline pipeline. This keeps list items intact when they contain code spans.
  // CRLF/CR input is normalized first so $-anchored block regexes match Windows-style bodies.
  const lines = source.replace(/\r\n?/g, "\n").split("\n");
  const out: string[] = [];
  let i = 0;
  while (i < lines.length) {
    // i is bounds-checked by the loop condition, so the index access is safe.
    const line = lines[i]!;
    const heading = HEADING_RE.exec(line);
    if (heading) {
      const level = heading[1]!.length;
      out.push(`<h${level}>${renderInline(heading[2]!)}</h${level}>`);
      i++;
      continue;
    }
    if (BULLET_RE.test(line)) {
      const collected = collectListItems(lines, i, BULLET_RE);
      out.push(`<ul>${collected.items.join("")}</ul>`);
      i = collected.next;
      continue;
    }
    if (NUMBERED_RE.test(line)) {
      const collected = collectListItems(lines, i, NUMBERED_RE);
      out.push(`<ol>${collected.items.join("")}</ol>`);
      i = collected.next;
      continue;
    }
    // GFM-style pipe table: header row, delimiter row (`:---:`), then body rows.
    // Prose with stray pipes stays literal — the delimiter row is the trigger.
    if (
      line.includes("|") &&
      i + 1 < lines.length &&
      lines[i + 1]!.includes("|") &&
      isTableDelimiter(lines[i + 1]!)
    ) {
      const headerCells = splitTableCells(line);
      const alignments = parseTableAlignments(lines[i + 1]!);
      const colCount = Math.max(headerCells.length, alignments.length);
      i += 2;
      const bodyRows: string[][] = [];
      while (i < lines.length && lines[i]!.includes("|")) {
        bodyRows.push(splitTableCells(lines[i]!));
        i++;
      }
      out.push(renderTable(headerCells, alignments, bodyRows, colCount));
      continue;
    }
    out.push(renderInline(line));
    i++;
  }
  return out.join("\n");
}

/**
 * Collects consecutive list items of one marker type. Blank lines between items
 * (loose lists) are absorbed into the same list when another item of the same
 * type follows, so a loose list renders as ONE <ul>/<ol> — browser-auto-numbered
 * and with a single block margin — instead of one single-item list per item
 * (which repeated "1." markers and block gaps). A blank line not followed by
 * another item of the same type ends the list.
 */
function collectListItems(
  lines: readonly string[],
  start: number,
  marker: RegExp,
): { items: string[]; next: number } {
  const items: string[] = [];
  let j = start;
  for (;;) {
    const m = marker.exec(lines[j]!);
    if (m) {
      items.push(`<li>${renderInline(m[1]!)}</li>`);
      j++;
      continue;
    }
    let k = j;
    while (k < lines.length && lines[k]!.trim() === "") {
      k++;
    }
    if (k > j && k < lines.length && marker.test(lines[k]!)) {
      j = k;
      continue;
    }
    break;
  }
  return { items, next: j };
}

/** Inline pipeline for one line (or heading/list-item content): code spans, links, emphasis. */
function renderInline(text: string): string {
  // Neutralize input that collides with the code sentinels (PUA chars pass escapeHtml untouched).
  const src = text.replace(/\uE001/g, "\uFFFD");
  // Code spans are extracted first and parked in sentinels (same idea as the link placeholders
  // in renderEmphasis) so the emphasis passes run over the whole line and can span across code
  // spans — **bold with `code` inside** — instead of fragmenting on every backtick pair.
  const codes: string[] = [];
  let plain = "";
  let i = 0;
  for (;;) {
    const open = src.indexOf("`", i);
    if (open === -1) {
      plain += src.slice(i);
      break;
    }
    const close = src.indexOf("`", open + 1);
    if (close === -1) {
      // Unpaired backtick: keep it as a literal character; parsing ends for the rest.
      plain += src.slice(i);
      break;
    }
    plain += src.slice(i, open);
    codes.push(src.slice(open + 1, close));
    plain += CODE_PLACEHOLDER(codes.length - 1);
    i = close + 1;
  }
  return restoreCodeSpans(renderEmphasis(escapeHtml(plain)), codes);
}

/** Swap code sentinels back for escaped <code> elements (content stays verbatim). */
function restoreCodeSpans(html: string, codes: readonly string[]): string {
  return html.replace(/\uE001C(\d+)\uE001/g, (_, n: string) =>
    `<code>${escapeHtml(codes[Number(n)] ?? "")}</code>`,
  );
}

/** Apply link + emphasis passes to an already-HTML-escaped segment. */
function renderEmphasis(segment: string): string {
  // Neutralize input that collides with the restore sentinels (PUA chars pass escapeHtml untouched).
  let s = segment.replace(/\uE000/g, "\uFFFD");

  // Links first, parked in placeholders so emphasis markers inside URLs can never be
  // re-interpreted; the label gets its own emphasis pass (no nested links).
  const links: string[] = [];
  s = s.replace(LINK_RE, (match, label: string, url: string) => {
    if (!SAFE_URL.test(url) || url.includes("\uE001")) {
      return match; // unknown/unsafe scheme, or a code sentinel inside the URL → keep as literal text
    }
    if (/^vault:/i.test(url)) {
      // Vault file reference: click delegation opens it inside Obsidian (no browser target).
      links.push(`<a href="${url}" data-vault-path="${url}" class="parley-vault-link">${applyEmphasis(label)}</a>`);
    } else {
      links.push(`<a href="${url}" target="_blank" rel="noopener noreferrer">${applyEmphasis(label)}</a>`);
    }
    return PLACEHOLDER(links.length - 1);
  });

  s = applyEmphasis(s);

  // Single-pass linear restore; only our own sentinels can remain (input ones neutralized above).
  return s.replace(/\uE000L(\d+)\uE000/g, (_, n: string) => links[Number(n)] ?? "");
}

/** Bold + italic only. Input must already be HTML-escaped. */
function applyEmphasis(text: string): string {
  let s = text;
  // Bold first so its markers are consumed before the single-* italic pass.
  s = s.replace(/\*\*([^*\n]+)\*\*/g, "<strong>$1</strong>");
  s = s.replace(/__([^_\n]+)__/g, "<strong>$1</strong>");
  // Italic: * has no word guard (CommonMark-compatible); _ is guarded so identifiers
  // like snake_case are never mangled.
  s = s.replace(/\*([^*\n]+)\*/g, "<em>$1</em>");
  s = s.replace(/(?<!\w)_([^_\n]+)_(?!\w)/g, "<em>$1</em>");
  return s;
}

/** A delimiter row is one or more `:---:` cells and nothing else. */
function isTableDelimiter(line: string): boolean {
  const cells = splitTableCells(line);
  return cells.length > 0 && cells.every((c) => TABLE_DELIM_CELL_RE.test(c));
}

/**
 * Split a pipe-table row into trimmed cells: drop the optional edge pipes, split on
 * unescaped `|`, then unescape `\|` so cell content can keep literal pipes.
 */
function splitTableCells(line: string): string[] {
  let s = line.trim();
  if (s.startsWith("|")) s = s.slice(1);
  if (s.endsWith("|") && !s.endsWith("\\|")) s = s.slice(0, -1);
  return s.split(/(?<!\\)\|/).map((c) => c.trim().replace(/\\\|/g, "|"));
}

/** Per-column text alignment from the delimiter row (`:---` left, `---:` right, `:---:` center). */
function parseTableAlignments(delimLine: string): (string | null)[] {
  return splitTableCells(delimLine).map((cell) => {
    const left = cell.startsWith(":");
    const right = cell.endsWith(":");
    if (left && right) return "center";
    if (right) return "right";
    if (left) return "left";
    return null;
  });
}

/**
 * Build the table HTML. Body rows are padded with empty cells or truncated to the header
 * column count (GFM behavior); every cell goes through the inline pipeline.
 */
function renderTable(
  header: readonly string[],
  alignments: readonly (string | null)[],
  bodyRows: readonly (readonly string[])[],
  colCount: number,
): string {
  const rowHtml = (cells: readonly string[], tag: string): string =>
    Array.from({ length: colCount }, (_, col) => {
      const align = alignments[col];
      const style = align ? ` style="text-align: ${align}"` : "";
      return `<${tag}${style}>${renderInline(cells[col] ?? "")}</${tag}>`;
    }).join("");
  const thead = `<thead><tr>${rowHtml(header, "th")}</tr></thead>`;
  const tbody =
    bodyRows.length > 0
      ? `<tbody>${bodyRows.map((r) => `<tr>${rowHtml(r, "td")}</tr>`).join("")}</tbody>`
      : "";
  return `<div class="parley-table-wrap"><table>${thead}${tbody}</table></div>`;
}
