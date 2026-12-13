import { describe, expect, it } from "vitest";
import type { ThreadAnchor } from "../src/protocol";
import { formatAnchorRange, isAnchorUnhealthy, shortFilePath } from "../src/ui/anchorLabel";
import { formatMessageTimestamp } from "../src/ui/formatTimestamp";

describe("formatMessageTimestamp", () => {
  it("formats valid ISO UTC timestamp in local time without relative text", () => {
    const iso = "2026-03-05T04:07:00Z";
    const expectedDate = new Date(iso);
    const pad = (n: number) => String(n).padStart(2, "0");
    const expected = `${expectedDate.getFullYear()}-${pad(expectedDate.getMonth() + 1)}-${pad(expectedDate.getDate())} ${pad(expectedDate.getHours())}:${pad(expectedDate.getMinutes())}`;

    expect(formatMessageTimestamp(iso, { hasLocalTimeZone: () => true })).toBe(expected);
  });

  it("falls back to explicit UTC suffix with zero-padding when local timezone is unavailable", () => {
    expect(
      formatMessageTimestamp("2026-01-05T04:07:00Z", { hasLocalTimeZone: () => false }),
    ).toBe("2026-01-05 04:07 UTC");
  });

  it("returns empty string for invalid or empty timestamps", () => {
    expect(formatMessageTimestamp("")).toBe("");
    expect(formatMessageTimestamp("   ")).toBe("");
    expect(formatMessageTimestamp("not-a-date")).toBe("");
  });
});

describe("formatAnchorRange & isAnchorUnhealthy", () => {
  const makeMdAnchor = (
    overrides: Partial<Extract<ThreadAnchor, { kind: "markdown_text" }>> = {},
  ): ThreadAnchor => ({
    kind: "markdown_text",
    status: "attached",
    exact: "hello",
    current_text: "hello",
    prefix: "",
    suffix: "",
    start_line: 12,
    end_line: 14,
    start_offset: 0,
    end_offset: 5,
    ...overrides,
  });

  it("formats multi-line and single-line markdown anchors compactly", () => {
    expect(formatAnchorRange(makeMdAnchor({ start_line: 12, end_line: 14 }))).toBe("L12–14");
    expect(formatAnchorRange(makeMdAnchor({ start_line: 21, end_line: 21 }))).toBe("L21");
  });

  it("formats non-text anchors", () => {
    expect(formatAnchorRange({ kind: "file", status: "attached" })).toBe("file");
    expect(
      formatAnchorRange({
        kind: "image_region",
        status: "attached",
        x: 0,
        y: 0,
        w: 10,
        h: 10,
      }),
    ).toBe("image_region");
  });

  it("detects drifted and orphaned markdown anchors", () => {
    expect(isAnchorUnhealthy(makeMdAnchor({ status: "attached" }))).toBe(false);
    expect(isAnchorUnhealthy(makeMdAnchor({ status: "drifted" }))).toBe(true);
    expect(isAnchorUnhealthy(makeMdAnchor({ status: "orphaned" }))).toBe(true);
    expect(isAnchorUnhealthy({ kind: "file", status: "drifted" })).toBe(false);
  });
});

describe("shortFilePath", () => {
  it("keeps the last two segments for nested vault paths", () => {
    expect(shortFilePath("gamedev/automation-builder-game/04-narrative/README.md")).toBe(
      "04-narrative/README.md",
    );
  });

  it("returns the bare file name for vault-root files", () => {
    expect(shortFilePath("README.md")).toBe("README.md");
  });

  it("normalizes Windows separators and leading slashes", () => {
    expect(shortFilePath("vault\\sub\\file.md")).toBe("sub/file.md");
    expect(shortFilePath("/a/b/c.md")).toBe("b/c.md");
  });
});
