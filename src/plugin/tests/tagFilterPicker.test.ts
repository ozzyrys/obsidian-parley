import { describe, expect, it } from "vitest";
import { parseSearchDraft } from "../src/ui/TagFilterPicker";

describe("parseSearchDraft", () => {
  it("treats empty and plain text as search only", () => {
    expect(parseSearchDraft("")).toEqual({
      searchText: "",
      tagDraft: null,
      prefixBeforeHash: "",
    });
    expect(parseSearchDraft("hello world")).toEqual({
      searchText: "hello world",
      tagDraft: null,
      prefixBeforeHash: "hello world",
    });
  });

  it("does not trigger tag mode for mid-word #", () => {
    expect(parseSearchDraft("C#")).toEqual({
      searchText: "C#",
      tagDraft: null,
      prefixBeforeHash: "C#",
    });
    expect(parseSearchDraft("issue#12")).toEqual({
      searchText: "issue#12",
      tagDraft: null,
      prefixBeforeHash: "issue#12",
    });
  });

  it("parses leading # and trailing #tag tokens", () => {
    expect(parseSearchDraft("#")).toEqual({
      searchText: "",
      tagDraft: "",
      prefixBeforeHash: "",
    });
    expect(parseSearchDraft("#bu")).toEqual({
      searchText: "",
      tagDraft: "bu",
      prefixBeforeHash: "",
    });
    expect(parseSearchDraft("quote #bu")).toEqual({
      searchText: "quote",
      tagDraft: "bu",
      prefixBeforeHash: "quote ",
    });
    expect(parseSearchDraft("quote #")).toEqual({
      searchText: "quote",
      tagDraft: "",
      prefixBeforeHash: "quote ",
    });
  });

  it("ignores # tokens followed by more whitespace-separated text", () => {
    expect(parseSearchDraft("quote #bug more")).toEqual({
      searchText: "quote #bug more",
      tagDraft: null,
      prefixBeforeHash: "quote #bug more",
    });
  });
});
