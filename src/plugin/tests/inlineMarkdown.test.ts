import { describe, expect, it } from "vitest";
import { renderInlineMarkdown } from "../src/ui/inlineMarkdown";

describe("renderInlineMarkdown — plain text & escaping", () => {
  it("passes plain text through unchanged", () => {
    expect(renderInlineMarkdown("hello world")).toBe("hello world");
  });

  it("escapes HTML so agent output cannot inject markup", () => {
    expect(renderInlineMarkdown('<script>alert("x")</script>')).toBe(
      "&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;",
    );
  });

  it("keeps newlines as-is (CSS pre-wrap renders them)", () => {
    expect(renderInlineMarkdown("line1\nline2")).toBe("line1\nline2");
  });

  it("does not match emphasis across newlines", () => {
    expect(renderInlineMarkdown("a **b\nc** d")).toBe("a **b\nc** d");
  });
});

describe("renderInlineMarkdown — code spans", () => {
  it("renders single-backtick code spans", () => {
    expect(renderInlineMarkdown("use `foo` here")).toBe("use <code>foo</code> here");
  });

  it("escapes code span content and applies no markdown inside", () => {
    expect(renderInlineMarkdown("`a<b **x**`")).toBe("<code>a&lt;b **x**</code>");
  });

  it("renders multiple spans in one message", () => {
    expect(renderInlineMarkdown("`a` mid `b`")).toBe("<code>a</code> mid <code>b</code>");
  });

  it("treats an unpaired backtick as literal text", () => {
    expect(renderInlineMarkdown("a ` b c")).toBe("a ` b c");
  });
});

describe("renderInlineMarkdown — emphasis", () => {
  it("renders **bold** and __bold__", () => {
    expect(renderInlineMarkdown("**b**")).toBe("<strong>b</strong>");
    expect(renderInlineMarkdown("__b__")).toBe("<strong>b</strong>");
  });

  it("renders *italic* and _italic_", () => {
    expect(renderInlineMarkdown("*i*")).toBe("<em>i</em>");
    expect(renderInlineMarkdown("_i_")).toBe("<em>i</em>");
  });

  it("never mangles snake_case identifiers", () => {
    expect(renderInlineMarkdown("snake_case_name and a _x_ b")).toBe(
      "snake_case_name and a <em>x</em> b",
    );
  });

  it("renders ***bold-italic*** as nested emphasis", () => {
    expect(renderInlineMarkdown("***x***")).toBe("<em><strong>x</strong></em>");
  });

  it("leaves unpaired markers literal", () => {
    // Note: "a ** b and *c" is NOT a valid negative case — the second * of "**"
    // pairs with the trailing single *, forming one italic span (CommonMark-like).
    expect(renderInlineMarkdown("a ** b and c")).toBe("a ** b and c");
    expect(renderInlineMarkdown("x *y")).toBe("x *y");
  });
});

describe("renderInlineMarkdown — links", () => {
  const anchor = (url: string, label = "t") =>
    `<a href="${url}" target="_blank" rel="noopener noreferrer">${label}</a>`;

  it("renders http(s) and mailto links", () => {
    expect(renderInlineMarkdown("[t](https://example.com/a)")).toBe(anchor("https://example.com/a"));
    expect(renderInlineMarkdown("[m](mailto:x@y.z)")).toBe(anchor("mailto:x@y.z", "m"));
  });

  it("rejects unknown/unsafe schemes and keeps them literal", () => {
    expect(renderInlineMarkdown("[x](javascript:alert(1))")).toBe("[x](javascript:alert(1))");
    expect(renderInlineMarkdown("[x](data:text/html,hi)")).toBe("[x](data:text/html,hi)");
    expect(renderInlineMarkdown("[x](obsidian://open)")).toBe("[x](obsidian://open)");
  });

  it("escapes the label so raw HTML cannot ride inside a link", () => {
    expect(renderInlineMarkdown("[<img src=x onerror=alert(1)>](https://example.com)")).toBe(
      anchor("https://example.com", "&lt;img src=x onerror=alert(1)&gt;"),
    );
  });

  it("does not corrupt URLs containing emphasis markers (URLs parked before emphasis passes)", () => {
    expect(renderInlineMarkdown("[x](https://e.com/a*b*c)")).toBe(anchor("https://e.com/a*b*c", "x"));
  });

  it("keeps emphasis already rendered inside the label", () => {
    expect(renderInlineMarkdown("[**b**](https://example.com)")).toBe(
      anchor("https://example.com", "<strong>b</strong>"),
    );
  });

  it("restores multiple links in order (pins restore indexing)", () => {
    expect(renderInlineMarkdown("[a](https://e.com/1) mid [b](https://e.com/2)")).toBe(
      `${anchor("https://e.com/1", "a")} mid ${anchor("https://e.com/2", "b")}`,
    );
  });

  it("keeps entity-encoded schemes literal (escape-before-validate contract)", () => {
    // Paren-free payload so LINK_RE matches and the URL is genuinely validated: escaping turns
    // &#115; into &amp;#115; before the scheme check, so "java&amp;#115;cript:" fails SAFE_URL.
    expect(renderInlineMarkdown("[x](java&#115;cript:alert)")).toBe("[x](java&amp;#115;cript:alert)");
  });

  it("round-trips & in URL query strings as &amp;", () => {
    expect(renderInlineMarkdown("[x](https://e.com/?a=1&b=2)")).toBe(anchor("https://e.com/?a=1&amp;b=2", "x"));
  });

  it("neutralizes PUA chars that collide with restore sentinels", () => {
    const hostile = `[a](https://e.com/1) \uE000L0\uE000 [b](https://e.com/2)`;
    expect(renderInlineMarkdown(hostile)).toBe(
      `${anchor("https://e.com/1", "a")} \uFFFDL0\uFFFD ${anchor("https://e.com/2", "b")}`,
    );
  });
});

describe("renderInlineMarkdown — combinations", () => {
  it("mixes code, bold, italic, and links in one message", () => {
    expect(
      renderInlineMarkdown("**bold** *it* `code` [l](https://e.com)"),
    ).toBe("<strong>bold</strong> <em>it</em> <code>code</code> " +
      '<a href="https://e.com" target="_blank" rel="noopener noreferrer">l</a>');
  });

  it("renders bold wrapping a link", () => {
    expect(renderInlineMarkdown("**[x](https://e.com)**")).toBe(
      "<strong><a href=\"https://e.com\" target=\"_blank\" rel=\"noopener noreferrer\">x</a></strong>",
    );
  });
});

describe("renderInlineMarkdown — block syntax (headings + lists)", () => {
  it("renders # through ###### as headings", () => {
    expect(renderInlineMarkdown("# One")).toBe("<h1>One</h1>");
    expect(renderInlineMarkdown("## Two")).toBe("<h2>Two</h2>");
    expect(renderInlineMarkdown("###### Six")).toBe("<h6>Six</h6>");
  });

  it("keeps 7+ hashes and #without-space literal", () => {
    expect(renderInlineMarkdown("####### Seven")).toBe("####### Seven");
    expect(renderInlineMarkdown("#nospace")).toBe("#nospace");
  });

  it("renders inline syntax inside headings", () => {
    expect(renderInlineMarkdown("# A **bold** heading and `code`")).toBe(
      "<h1>A <strong>bold</strong> heading and <code>code</code></h1>",
    );
  });

  it("groups consecutive bullet lines into one <ul>", () => {
    expect(renderInlineMarkdown("- a\n- b\n- c")).toBe("<ul><li>a</li><li>b</li><li>c</li></ul>");
  });

  it("accepts * as a bullet marker", () => {
    expect(renderInlineMarkdown("* a\n* b")).toBe("<ul><li>a</li><li>b</li></ul>");
  });

  it("groups consecutive numbered lines into one <ol>", () => {
    expect(renderInlineMarkdown("1. first\n2. second")).toBe("<ol><li>first</li><li>second</li></ol>");
  });

  it("renders inline syntax inside list items (code spans keep the item intact)", () => {
    expect(renderInlineMarkdown("- **bold** and `code` and [link](https://e.com)")).toBe(
      '<ul><li><strong>bold</strong> and <code>code</code> and <a href="https://e.com" target="_blank" rel="noopener noreferrer">link</a></li></ul>',
    );
  });

  it("splits lists interrupted by plain text", () => {
    expect(renderInlineMarkdown("- a\ntext\n- b")).toBe("<ul><li>a</li></ul>\ntext\n<ul><li>b</li></ul>");
  });

  it("keeps paragraphs and blank lines around blocks intact", () => {
    expect(renderInlineMarkdown("First.\n\n- item\n\nSecond.")).toBe(
      "First.\n\n<ul><li>item</li></ul>\n\nSecond.",
    );
  });

  it("escapes HTML in headings and list items like everywhere else", () => {
    expect(renderInlineMarkdown("# <script>alert(1)</script>\n- <img src=x onerror=alert(1)>")).toBe(
      "<h1>&lt;script&gt;alert(1)&lt;/script&gt;</h1>\n<ul><li>&lt;img src=x onerror=alert(1)&gt;</li></ul>",
    );
  });

  it("pins the live-demo message: heading, paragraphs, and both list kinds together", () => {
    const src = [
      "Now lists and headings:",
      "",
      "# This heading renders",
      "",
      "First paragraph.",
      "",
      "Second paragraph after a blank line.",
      "",
      "- bullet one with **bold** inside",
      "- bullet two",
      "1. numbered one",
      "2. numbered two",
    ].join("\n");
    expect(renderInlineMarkdown(src)).toBe(
      [
        "Now lists and headings:",
        "",
        "<h1>This heading renders</h1>",
        "",
        "First paragraph.",
        "",
        "Second paragraph after a blank line.",
        "",
        "<ul><li>bullet one with <strong>bold</strong> inside</li><li>bullet two</li></ul>",
        "<ol><li>numbered one</li><li>numbered two</li></ol>",
      ].join("\n"),
    );
  });

  it("keeps multi-line code spans literal (backticks pair per line only)", () => {
    // Documented limitation: a backtick pair spanning lines stays literal rather than
    // breaking list/heading structure — fenced blocks remain unsupported.
    expect(renderInlineMarkdown("`a\nb`")).toBe("`a\nb`");
  });

  it("normalizes CRLF input so block detection works on Windows line endings", () => {
    expect(renderInlineMarkdown("# H\r\n- a\r\n- b\r")).toBe(
      "<h1>H</h1>\n<ul><li>a</li><li>b</li></ul>\n",
    );
  });

  it("keeps marker-like lines without proper spacing literal", () => {
    expect(renderInlineMarkdown("-")).toBe("-");
    expect(renderInlineMarkdown("*")).toBe("*");
    expect(renderInlineMarkdown("1.")).toBe("1.");
    expect(renderInlineMarkdown("  - indented stays literal")).toBe("  - indented stays literal");
    expect(renderInlineMarkdown("-- item")).toBe("-- item");
  });
});

describe("renderInlineMarkdown — emphasis spanning code spans", () => {
  it("bolds text with a code span inside (agent heading pattern)", () => {
    expect(renderInlineMarkdown("**2. Home — new `dir/file.md` (skeleton)**")).toBe(
      "<strong>2. Home — new <code>dir/file.md</code> (skeleton)</strong>",
    );
  });

  it("bolds mid-sentence text with a code span inside", () => {
    expect(renderInlineMarkdown("the **Cradle host `core.md` §3** stays vague")).toBe(
      "the <strong>Cradle host <code>core.md</code> §3</strong> stays vague",
    );
  });

  it("handles multiple code spans inside one bold", () => {
    expect(renderInlineMarkdown("**a `x` b `y` c**")).toBe(
      "<strong>a <code>x</code> b <code>y</code> c</strong>",
    );
  });

  it("italics text with a code span inside", () => {
    expect(renderInlineMarkdown("*see `docs/x.md` now*")).toBe(
      "<em>see <code>docs/x.md</code> now</em>",
    );
  });

  it("bolds with a code span inside a list item", () => {
    expect(renderInlineMarkdown("- **Why:** see `a.md`")).toBe(
      "<ul><li><strong>Why:</strong> see <code>a.md</code></li></ul>",
    );
  });

  it("keeps emphasis markers literal inside code spans", () => {
    expect(renderInlineMarkdown("`**not bold**` and `x`")).toBe(
      "<code>**not bold**</code> and <code>x</code>",
    );
  });

  it("keeps a code sentinel inside a link URL literal (no broken href)", () => {
    expect(renderInlineMarkdown("[x](https://e.com/`f`)")).toBe(
      "[x](https://e.com/<code>f</code>)",
    );
  });

  it("restores code spans inside bold link labels", () => {
    expect(renderInlineMarkdown("**[see `a.md`](https://e.com)**")).toBe(
      '<strong><a href="https://e.com" target="_blank" rel="noopener noreferrer">see <code>a.md</code></a></strong>',
    );
  });
});

describe("renderInlineMarkdown — pipe tables", () => {
  it("renders a GFM table with header, delimiter, and body rows", () => {
    const src = ["| a | b |", "| --- | --- |", "| 1 | 2 |"].join("\n");
    expect(renderInlineMarkdown(src)).toBe(
      '<div class="parley-table-wrap"><table><thead><tr><th>a</th><th>b</th></tr></thead><tbody><tr><td>1</td><td>2</td></tr></tbody></table></div>',
    );
  });

  it("applies column alignment from the delimiter row", () => {
    const src = ["| l | c | r |", "| :-- | :-: | --: |", "| 1 | 2 | 3 |"].join("\n");
    expect(renderInlineMarkdown(src)).toContain('<th style="text-align: left">l</th>');
    expect(renderInlineMarkdown(src)).toContain('<th style="text-align: center">c</th>');
    expect(renderInlineMarkdown(src)).toContain('<th style="text-align: right">r</th>');
  });

  it("renders inline markdown inside cells", () => {
    const src = ["| h |", "| --- |", "| **b** `c` |"].join("\n");
    expect(renderInlineMarkdown(src)).toContain("<td><strong>b</strong> <code>c</code></td>");
  });

  it("pads short rows and truncates long rows to the header column count", () => {
    const src = ["| a | b | c |", "| --- | --- | --- |", "| 1 |", "| 1 | 2 | 3 | 4 |"].join("\n");
    expect(renderInlineMarkdown(src)).toContain("<tr><td>1</td><td></td><td></td></tr>");
    expect(renderInlineMarkdown(src)).toContain("<tr><td>1</td><td>2</td><td>3</td></tr>");
  });

  it("unescapes escaped pipes inside cells", () => {
    const src = ["| a |", "| --- |", "| x \\| y |"].join("\n");
    expect(renderInlineMarkdown(src)).toContain("<td>x | y</td>");
  });

  it("keeps pipe prose without a delimiter row literal", () => {
    expect(renderInlineMarkdown("a | b\nc | d")).toBe("a | b\nc | d");
  });

  it("ends the table at a blank line and resumes normal rendering", () => {
    const src = ["| a |", "| --- |", "| 1 |", "", "para"].join("\n");
    const html = renderInlineMarkdown(src);
    expect(html).toContain("<td>1</td>");
    expect(html.endsWith("para")).toBe(true);
  });

  it("renders a header-only table without a tbody", () => {
    expect(renderInlineMarkdown("| a | b |\n| --- | --- |")).toBe(
      '<div class="parley-table-wrap"><table><thead><tr><th>a</th><th>b</th></tr></thead></table></div>',
    );
  });

  it("renders the real agent world-parameters table shape", () => {
    const src = [
      "| Parameter | Value | Status | Directional notes |",
      "|---|---|---|---|",
      "| Stellar system configuration | _TBD_ | open | Binary star system → more solar energy |",
    ].join("\n");
    const html = renderInlineMarkdown(src);
    expect(html).toContain("<th>Parameter</th>");
    expect(html).toContain("<td><em>TBD</em></td>");
    expect(html).toContain("<td>open</td>");
  });
});

describe("renderInlineMarkdown — vault links", () => {
  it("renders vault: links with data-vault-path and no browser target", () => {
    const html = renderInlineMarkdown("[game-bible.md](vault:docs/design/game-bible.md)");
    expect(html).toContain('data-vault-path="vault:docs/design/game-bible.md"');
    expect(html).toContain("parley-vault-link");
    expect(html).not.toContain("target=");
  });

  it("keeps external links as plain browser anchors", () => {
    const html = renderInlineMarkdown("[source](https://example.com/a)");
    expect(html).toContain('href="https://example.com/a"');
    expect(html).toContain('target="_blank"');
    expect(html).not.toContain("data-vault-path");
  });

  it("keeps unsafe schemes as literal text", () => {
    expect(renderInlineMarkdown("[x](javascript:alert(1))")).toBe("[x](javascript:alert(1))");
  });
});

describe("renderInlineMarkdown — loose lists", () => {
  it("absorbs blank lines between numbered items into one <ol>", () => {
    expect(renderInlineMarkdown("1. a\n\n1. b\n\n1. c")).toBe(
      "<ol><li>a</li><li>b</li><li>c</li></ol>",
    );
  });

  it("absorbs blank lines between bullet items into one <ul>", () => {
    expect(renderInlineMarkdown("- a\n\n- b")).toBe("<ul><li>a</li><li>b</li></ul>");
  });

  it("ends the list when a blank line is not followed by another item", () => {
    expect(renderInlineMarkdown("1. a\n\nparagraph")).toBe("<ol><li>a</li></ol>\n\nparagraph");
  });

  it("does not merge different marker types across a blank line", () => {
    expect(renderInlineMarkdown("- a\n\n1. b")).toBe("<ul><li>a</li></ul>\n\n<ol><li>b</li></ol>");
  });
});
