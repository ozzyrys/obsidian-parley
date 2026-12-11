import { describe, expect, it, vi } from "vitest";
import { extractDroppedPaths, isDarkSurfaceColor } from "../src/terminal/XtermPane";

vi.mock("@xterm/xterm", () => ({ Terminal: class {} }));
vi.mock("@xterm/addon-fit", () => ({ FitAddon: class {} }));
vi.mock("@xterm/addon-webgl", () => ({ WebglAddon: class {} }));

describe("Obsidian terminal file drops", () => {
  it.each(["folder/literal%20name.md", "folder/100% done.md"])(
    "decodes the file URI exactly once for %s",
    (file) => {
      const transfer = {
        getData: (type: string) => type === "text/uri-list" ? `obsidian://open?file=${encodeURIComponent(file)}` : "",
        files: [],
      } as unknown as DataTransfer;
      expect(extractDroppedPaths(transfer)).toEqual([file]);
    },
  );
});

describe("isDarkSurfaceColor", () => {
  it("classifies dark charcoal surfaces as dark", () => {
    expect(isDarkSurfaceColor("#19191b")).toBe(true);
    expect(isDarkSurfaceColor("rgb(25, 25, 27)")).toBe(true);
    expect(isDarkSurfaceColor("#111")).toBe(true);
  });

  it("classifies light paper surfaces as light", () => {
    expect(isDarkSurfaceColor("#ffffff")).toBe(false);
    expect(isDarkSurfaceColor("rgb(255, 255, 255)")).toBe(false);
    expect(isDarkSurfaceColor("#f7f7f8")).toBe(false);
  });

  it("returns null for transparent or unparseable colors", () => {
    expect(isDarkSurfaceColor("")).toBeNull();
    expect(isDarkSurfaceColor("transparent")).toBeNull();
    expect(isDarkSurfaceColor("rgba(0, 0, 0, 0)")).toBeNull();
    expect(isDarkSurfaceColor("var(--background-primary)")).toBeNull();
  });
});
