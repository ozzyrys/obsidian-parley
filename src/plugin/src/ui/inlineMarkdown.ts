/**
 * Minimal markdown for thread message bodies (decision 2026-11-13, docs/progress/09 §2;
 * block-level extension same day). Applied to agent AND user messages alike — the renderer
 * is role-agnostic by construction.
 *
 * Block level: `#`–`######` headings, `- `/`* ` bullet lists, `N. ` numbered lists —
 * consecutive matching lines group into one list element.
 * Inline level: `code spans`, **bold**, __bold__, *italic*, _italic_, [text](url) with
 * http(s)/mailto URLs only.
 *
 * Security: everything is HTML-escaped before any tag is emitted, so message output can
 * never inject raw HTML (XSS-safe without a sanitizer). Fenced code blocks are unsupported;
 * backticks pair within one line only (unpaired ones stay literal), so multi-line `code`
 * spans degrade to literal text rather than breaking list/heading structure. Input line
 * endings are normalized (CRLF/CR → LF) before block detection; indented bullets and
 * `N)`-style items stay literal (minimal subset).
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

const SAFE_URL = /^(https?:\/\/|mailto:)/i;
const LINK_RE = /\[([^\]\n]+)\]\(([^()\s]+)\)/g;

// Private-use-area sentinels: inert to the emphasis passes (no * or _), unique per link.
const PLACEHOLDER = (index: number) => `\uE000L${index}\uE000`;

const HEADING_RE = /^(#{1,6})\s+(.*)$/;
const BULLET_RE = /^[-*]\s+(.*)$/;
const NUMBERED_RE = /^\d+\.\s+(.*)$/;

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
      const items: string[] = [];
      while (i < lines.length) {
        const m = BULLET_RE.exec(lines[i]!);
        if (!m) break;
        items.push(`<li>${renderInline(m[1]!)}</li>`);
        i++;
      }
      out.push(`<ul>${items.join("")}</ul>`);
      continue;
    }
    if (NUMBERED_RE.test(line)) {
      const items: string[] = [];
      while (i < lines.length) {
        const m = NUMBERED_RE.exec(lines[i]!);
        if (!m) break;
        items.push(`<li>${renderInline(m[1]!)}</li>`);
        i++;
      }
      out.push(`<ol>${items.join("")}</ol>`);
      continue;
    }
    out.push(renderInline(line));
    i++;
  }
  return out.join("\n");
}

/** Inline pipeline for one line (or heading/list-item content): code spans, links, emphasis. */
function renderInline(text: string): string {
  const out: string[] = [];
  let i = 0;
  for (;;) {
    const open = text.indexOf("`", i);
    if (open === -1) {
      out.push(renderEmphasis(escapeHtml(text.slice(i))));
      return out.join("");
    }
    const close = text.indexOf("`", open + 1);
    if (close === -1) {
      // Unpaired backtick: keep it as a literal character; parsing continues for the rest.
      out.push(renderEmphasis(escapeHtml(text.slice(i))));
      return out.join("");
    }
    if (open > i) {
      out.push(renderEmphasis(escapeHtml(text.slice(i, open))));
    }
    // Code span content is verbatim (escaped) — no markdown inside.
    out.push(`<code>${escapeHtml(text.slice(open + 1, close))}</code>`);
    i = close + 1;
  }
}

/** Apply link + emphasis passes to an already-HTML-escaped segment. */
function renderEmphasis(segment: string): string {
  // Neutralize input that collides with the restore sentinels (PUA chars pass escapeHtml untouched).
  let s = segment.replace(/\uE000/g, "\uFFFD");

  // Links first, parked in placeholders so emphasis markers inside URLs can never be
  // re-interpreted; the label gets its own emphasis pass (no nested links).
  const links: string[] = [];
  s = s.replace(LINK_RE, (match, label: string, url: string) => {
    if (!SAFE_URL.test(url)) {
      return match; // unknown/unsafe scheme → keep as literal text
    }
    links.push(`<a href="${url}" target="_blank" rel="noopener noreferrer">${applyEmphasis(label)}</a>`);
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
