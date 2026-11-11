import { describe, expect, it, vi } from "vitest";
import { extractDroppedPaths } from "../src/terminal/XtermPane";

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
