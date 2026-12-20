import { describe, expect, it } from "vitest";
import type { CommentThread, ThreadAnchor } from "../src/protocol";
import { createParleyStore, selectFilteredThreads, selectStagedDrafts, sortSummaries } from "../src/state/store";

const fileAnchor: ThreadAnchor = {
  kind: "file",
  status: "attached",
};

function makeThread(overrides: Partial<CommentThread> = {}): CommentThread {
  return {
    id: overrides.id ?? `thr_${Math.random().toString(36).slice(2, 10)}`,
    status: "open",
    pending_state: "idle",
    active_batch_id: null,
    unread: false,
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-01T00:00:00Z",
    resolved_at: null,
    anchor: fileAnchor,
    messages: [],
    suggestion: null,
    tags: [],
    ...overrides,
  };
}

describe("selectStagedDrafts", () => {
  it("stages open draft threads by default and ignores non-drafts", () => {
    const store = createParleyStore();
    const draftA = makeThread({ id: "thr_a", pending_state: "draft" });
    const draftB = makeThread({ id: "thr_b", pending_state: "draft" });
    const idle = makeThread({ id: "thr_c", pending_state: "idle" });

    store.getState().upsertThread("notes/a.md", draftA);
    store.getState().upsertThread("notes/b.md", draftB);
    store.getState().upsertThread("notes/a.md", idle);

    const staged = selectStagedDrafts(store.getState());
    expect(staged.items.map((s) => s.thread.id).sort()).toEqual(["thr_a", "thr_b"]);
    expect(staged.fileCount).toBe(2);
  });

  it("excludes resolved drafts from staging", () => {
    const store = createParleyStore();
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_done", pending_state: "draft", status: "resolved" }),
    );

    expect(selectStagedDrafts(store.getState()).items).toEqual([]);
  });

  it("preserves manual unchecking across unrelated thread updates", () => {
    const store = createParleyStore();
    const draftA = makeThread({ id: "thr_a", pending_state: "draft" });
    store.getState().upsertThread("notes/a.md", draftA);

    store.getState().toggleDraftStaged("thr_a", false);
    expect(selectStagedDrafts(store.getState()).items).toEqual([]);

    // Unrelated upsert must not re-stage the unchecked draft.
    store.getState().upsertThread(
      "notes/other.md",
      makeThread({ id: "thr_z", pending_state: "draft" }),
    );
    expect(selectStagedDrafts(store.getState()).items.map((s) => s.thread.id)).toEqual([
      "thr_z",
    ]);

    // Toggling without an explicit flag flips it back to staged.
    store.getState().toggleDraftStaged("thr_a");
    const ids = selectStagedDrafts(store.getState())
      .items.map((s) => s.thread.id)
      .sort();
    expect(ids).toEqual(["thr_a", "thr_z"]);
  });

  it("clearExcludeOnDispatch re-stages previously unchecked drafts", () => {
    const store = createParleyStore();
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_a", pending_state: "draft" }),
    );
    store.getState().toggleDraftStaged("thr_a", false);

    store.getState().clearExcludeOnDispatch(["thr_a"]);
    expect(selectStagedDrafts(store.getState()).items.map((s) => s.thread.id)).toEqual([
      "thr_a",
    ]);
  });
});

describe("upsertThread / removeThreadById", () => {
  it("upserts into both per-file and vault-wide collections", () => {
    const store = createParleyStore();
    const thread = makeThread({ id: "thr_1" });
    store.getState().upsertThread("notes/a.md", thread);

    const fileThreads = store.getState().threadsByFile["notes/a.md"] ?? [];
    expect(fileThreads.map((t) => t.id)).toEqual(["thr_1"]);
    expect(store.getState().vaultThreadSummaries).toHaveLength(1);

    const updated = { ...thread, unread: true };
    store.getState().upsertThread("notes/a.md", updated);
    expect(store.getState().threadsByFile["notes/a.md"]).toHaveLength(1);
    expect(store.getState().vaultThreadSummaries[0]?.thread.unread).toBe(true);
  });

  it("removeThreadById clears both collections and selection", () => {
    const store = createParleyStore();
    store.getState().upsertThread("notes/a.md", makeThread({ id: "thr_1" }));
    store.getState().setSelectedThread("thr_1");

    store.getState().removeThreadById("thr_1", "notes/a.md");
    expect(store.getState().threadsByFile["notes/a.md"]).toEqual([]);
    expect(store.getState().vaultThreadSummaries).toEqual([]);
    expect(store.getState().selectedThreadId).toBeNull();
  });
});

describe("upsertThread relocation (BUG-14)", () => {
  it("relocates a thread reported under a different path without duplicating its summary", () => {
    const store = createParleyStore();
    store.getState().upsertThread("notes/old.md", makeThread({ id: "thr_1" }));
    store.getState().upsertThread("notes/old.md", makeThread({ id: "thr_2" }));

    // The daemon reports thr_1 under its canonical path: the summary must
    // relocate, not append a duplicate (duplicate sidebar cards / double-counted drafts).
    store.getState().upsertThread(
      "notes/new.md",
      makeThread({ id: "thr_1", pending_state: "draft" }),
    );

    const summaries = store.getState().vaultThreadSummaries;
    expect(summaries).toHaveLength(2);
    expect(summaries.find((s) => s.thread.id === "thr_1")?.file_path).toBe("notes/new.md");
    expect(store.getState().threadsByFile["notes/old.md"]?.map((t) => t.id)).toEqual(["thr_2"]);
    expect(store.getState().threadsByFile["notes/new.md"]?.map((t) => t.id)).toEqual(["thr_1"]);
  });

  it("drops the stale bucket entirely when its last thread relocates", () => {
    const store = createParleyStore();
    store.getState().upsertThread("notes/old.md", makeThread({ id: "thr_1" }));

    store.getState().upsertThread("notes/new.md", makeThread({ id: "thr_1" }));

    expect(store.getState().threadsByFile["notes/old.md"]).toBeUndefined();
    expect(store.getState().vaultThreadSummaries).toHaveLength(1);
  });

  it("removeThreadById without a path scans every bucket", () => {
    const store = createParleyStore();
    store.getState().upsertThread("notes/a.md", makeThread({ id: "thr_1" }));
    store.getState().upsertThread("notes/b.md", makeThread({ id: "thr_2" }));

    store.getState().removeThreadById("thr_1");

    expect(store.getState().threadsByFile["notes/a.md"]).toEqual([]);
    expect(store.getState().threadsByFile["notes/b.md"]?.map((t) => t.id)).toEqual(["thr_2"]);
    expect(store.getState().vaultThreadSummaries.map((s) => s.thread.id)).toEqual(["thr_2"]);
  });

  it("replaceThreadsByFile swaps the whole per-file cache", () => {
    const store = createParleyStore();
    store.getState().upsertThread("notes/a.md", makeThread({ id: "thr_1" }));

    store.getState().replaceThreadsByFile({
      "notes/b.md": [makeThread({ id: "thr_2" })],
    });

    expect(Object.keys(store.getState().threadsByFile)).toEqual(["notes/b.md"]);
    expect(store.getState().threadsByFile["notes/b.md"]?.map((t) => t.id)).toEqual(["thr_2"]);
  });
});

describe("pendingNewThread", () => {
  it("defaults to null and round-trips through set/clear", () => {
    const store = createParleyStore();
    expect(store.getState().pendingNewThread).toBeNull();

    const pending = {
      filePath: "notes/a.md",
      anchor: fileAnchor,
      quote: "quoted text",
      location: "inline" as const,
    };
    store.getState().setPendingNewThread(pending);
    expect(store.getState().pendingNewThread).toEqual(pending);

    store.getState().clearPendingNewThread();
    expect(store.getState().pendingNewThread).toBeNull();
  });

  it("replaces an existing pending instead of accumulating", () => {
    const store = createParleyStore();
    store.getState().setPendingNewThread({
      filePath: "notes/a.md",
      anchor: fileAnchor,
      quote: null,
      location: "sidebar",
    });
    store.getState().setPendingNewThread({
      filePath: "notes/b.md",
      anchor: null,
      quote: null,
      location: "inline",
    });

    expect(store.getState().pendingNewThread).toMatchObject({
      filePath: "notes/b.md",
      location: "inline",
    });
  });
});

describe("selectFilteredThreads", () => {
  it("filters by active file in active_file scope and by vault in vault scope", () => {
    const store = createParleyStore();
    store.getState().setSidebarScope("active_file");
    store.getState().upsertThread("notes/a.md", makeThread({ id: "thr_a" }));
    store.getState().upsertThread("notes/b.md", makeThread({ id: "thr_b" }));

    store.getState().setActiveFilePath("notes/a.md");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "thr_a",
    ]);

    store.getState().setSidebarScope("vault");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id).sort()).toEqual([
      "thr_a",
      "thr_b",
    ]);
  });

  it("applies status filters; the All tab includes resolved threads", () => {
    const store = createParleyStore();
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_open" }),
    );
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_draft", pending_state: "draft" }),
    );
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_agent", pending_state: "pending_agent" }),
    );
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_unread", unread: true }),
    );
    store.getState().upsertThread(
      "notes/a.md",
      makeThread({ id: "thr_resolved", status: "resolved" }),
    );

    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id).sort()).toEqual([
      "thr_agent",
      "thr_draft",
      "thr_open",
      "thr_unread",
    ]);

    store.getState().setStatusFilter("drafts");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "thr_draft",
    ]);

    store.getState().setStatusFilter("pending_agent");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "thr_agent",
    ]);

    store.getState().setStatusFilter("unread");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "thr_unread",
    ]);

    store.getState().setStatusFilter("all");
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id).sort()).toEqual([
      "thr_agent",
      "thr_draft",
      "thr_open",
      "thr_resolved",
      "thr_unread",
    ]);
  });
});

describe("sortSummaries document", () => {
  function textAnchor(startOffset: number, endOffset: number): ThreadAnchor {
    return {
      kind: "markdown_text",
      status: "attached",
      exact: "text",
      current_text: "text",
      prefix: "",
      suffix: "",
      start_offset: startOffset,
      end_offset: endOffset,
      start_line: 1,
      end_line: 1,
    };
  }

  function makeSummary(filePath: string, thread: CommentThread) {
    return {
      file_path: filePath,
      thread,
      surrounding_context: null,
      context_start_line: null,
      context_end_line: null,
      target_pty_session_id: null,
    };
  }

  it("orders text-anchored threads by document offset, not activity", () => {
    const top = makeThread({
      id: "thr_top",
      anchor: textAnchor(0, 4),
      updated_at: "2026-01-03T00:00:00Z",
    });
    const bottom = makeThread({
      id: "thr_bottom",
      anchor: textAnchor(50, 60),
      updated_at: "2026-01-01T00:00:00Z",
    });

    // Input deliberately reversed and with a newer `updated_at` on the first item.
    expect(sortSummaries([makeSummary("notes/a.md", top), makeSummary("notes/a.md", bottom)], "document").map((s) => s.thread.id)).toEqual([
      "thr_top",
      "thr_bottom",
    ]);
  });

  it("groups by file path before ordering within a file", () => {
    const bFirst = makeThread({ id: "thr_b1", anchor: textAnchor(0, 2) });
    const aSecond = makeThread({ id: "thr_a2", anchor: textAnchor(9, 12) });
    const aFirst = makeThread({ id: "thr_a1", anchor: textAnchor(3, 6) });

    const summaries = [
      makeSummary("notes/b.md", bFirst),
      makeSummary("notes/a.md", aSecond),
      makeSummary("notes/a.md", aFirst),
    ];

    expect(sortSummaries(summaries, "document").map((s) => s.thread.id)).toEqual([
      "thr_a1",
      "thr_a2",
      "thr_b1",
    ]);
  });

  it("places non-text anchors after text anchors and ties on creation time", () => {
    const fileLevel = makeThread({ id: "thr_file", anchor: fileAnchor, created_at: "2026-01-02T00:00:00Z" });
    const textA = makeThread({ id: "thr_texta", anchor: textAnchor(5, 8), created_at: "2026-01-01T00:00:00Z" });

    expect(sortSummaries([makeSummary("notes/a.md", fileLevel), makeSummary("notes/a.md", textA)], "document").map((s) => s.thread.id)).toEqual([
      "thr_texta",
      "thr_file",
    ]);

    const tieA = makeThread({ id: "thr_tiea", anchor: textAnchor(5, 8), created_at: "2026-01-01T00:00:00Z" });
    const tieB = makeThread({ id: "thr_tieb", anchor: textAnchor(5, 8), created_at: "2026-01-03T00:00:00Z" });
    expect(sortSummaries([makeSummary("notes/a.md", tieB), makeSummary("notes/a.md", tieA)], "document").map((s) => s.thread.id)).toEqual([
      "thr_tiea",
      "thr_tieb",
    ]);
  });
});

import { filterSummaries, deriveTagCounts, sortSummaries as _sort } from "../src/state/store";
import { normalizeTags } from "../src/tags";

function summary(filePath: string, thread: CommentThread) {
  return { file_path: filePath, thread, surrounding_context: null, context_start_line: null, context_end_line: null, target_pty_session_id: null };
}
function msg(id: string, author: string, body: string): ThreadMessageLike {
  return { id, role: "user", author_name: author, body, delivery_state: "sent", batch_id: null, created_at: "2026-01-01T00:00:00Z" };
}
type ThreadMessageLike = CommentThread["messages"][number];

describe("normalizeTags (daemon vectors)", () => {
  it("lowercases, strips all whitespace, drops empties, dedupes first occurrence", () => {
    expect(normalizeTags([" Bug ", "BU G", "needs review", "", "   ", "bug"])).toEqual(["bug", "needsreview"]);
  });
  it("caps at 16 tags and 32 chars, dropping over-limit", () => {
    expect(normalizeTags(Array.from({ length: 20 }, (_, i) => `t${i}`))).toHaveLength(16);
    expect(normalizeTags(["x".repeat(33), "ok"])).toEqual(["ok"]);
    expect(normalizeTags([null, undefined, "a"] as never)).toEqual(["a"]);
  });
});

describe("filterSummaries search + tag OR", () => {
  const t1 = makeThread({ id: "s1", tags: ["bug"], anchor: { kind: "markdown_text", status: "attached", exact: "Hello World", current_text: "Hello World", prefix: "", suffix: "", start_offset: 0, end_offset: 11, start_line: 1, end_line: 1 }, messages: [msg("m1", "Alice", "Discussing the migration")] });
  const t2 = makeThread({ id: "s2", tags: ["docs"], messages: [msg("m2", "Bob", "hello there")] });
  const all = [summary("notes/alpha.md", t1), summary("notes/beta.md", t2)];
  const base = { summaries: all, sidebarScope: "vault" as const, activeFilePath: null, statusFilter: "open" as const };
  it("matches quote, file, tag, author, body case-insensitively", () => {
    expect(filterSummaries({ ...base, searchQuery: "hello world" }).map((s) => s.thread.id)).toEqual(["s1"]);
    expect(filterSummaries({ ...base, searchQuery: "BETA" }).map((s) => s.thread.id)).toEqual(["s2"]);
    expect(filterSummaries({ ...base, searchQuery: "BUG" }).map((s) => s.thread.id)).toEqual(["s1"]);
    expect(filterSummaries({ ...base, searchQuery: "alice" }).map((s) => s.thread.id)).toEqual(["s1"]);
    expect(filterSummaries({ ...base, searchQuery: "migration" }).map((s) => s.thread.id)).toEqual(["s1"]);
  });
  it("empty search passes all; tag filter is OR", () => {
    expect(filterSummaries({ ...base, selectedTags: ["bug", "docs"] })).toHaveLength(2);
    expect(filterSummaries({ ...base, selectedTags: ["docs"] }).map((s) => s.thread.id)).toEqual(["s2"]);
    expect(filterSummaries({ ...base, selectedTags: ["nope"] })).toEqual([]);
  });
});

describe("sortSummaries updated orders", () => {
  const mk = (id: string, updated: string, created: string) => makeThread({ id, updated_at: updated, created_at: created });
  const list = [summary("b.md", mk("old", "2026-01-01T00:00:00Z", "2026-01-01T00:00:00Z")), summary("a.md", mk("new", "2026-01-03T00:00:00Z", "2026-01-02T00:00:00Z")), summary("c.md", mk("mid", "2026-01-02T00:00:00Z", "2026-01-01T00:00:00Z"))];
  it("desc then asc, tie-break created then id", () => {
    expect(_sort(list, "updated_desc").map((s) => s.thread.id)).toEqual(["new", "mid", "old"]);
    expect(_sort(list, "updated_asc").map((s) => s.thread.id)).toEqual(["old", "mid", "new"]);
  });
});

describe("deriveTagCounts", () => {
  it("frequency-desc then alphabetical", () => {
    const list = [summary("a.md", makeThread({ id: "d1", tags: ["zeta", "alpha"] })), summary("b.md", makeThread({ id: "d2", tags: ["alpha"] })), summary("c.md", makeThread({ id: "d3", tags: ["mid"] }))];
    expect(deriveTagCounts(list)).toEqual([{ tag: "alpha", count: 2 }, { tag: "mid", count: 1 }, { tag: "zeta", count: 1 }]);
  });
});

describe("tag exclude filters", () => {
  it("filters out excluded tags while keeping untagged threads", () => {
    const store = createParleyStore();
    store.getState().setVaultThreadSummaries([
      summary("a.md", makeThread({ id: "t_bug", tags: ["bug"] })),
      summary("a.md", makeThread({ id: "t_both", tags: ["bug", "wontfix"] })),
      summary("a.md", makeThread({ id: "t_docs", tags: ["docs"] })),
      summary("a.md", makeThread({ id: "t_none", tags: [] })),
    ]);
    store.getState().setStatusFilter("all");
    store.getState().setSidebarScope("vault");
    store.getState().setExcludedTags(["wontfix"]);
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "t_bug",
      "t_docs",
      "t_none",
    ]);
  });

  it("combines include (OR) and exclude (NOT)", () => {
    const store = createParleyStore();
    store.getState().setVaultThreadSummaries([
      summary("a.md", makeThread({ id: "t_bug", tags: ["bug"] })),
      summary("a.md", makeThread({ id: "t_both", tags: ["bug", "wontfix"] })),
      summary("a.md", makeThread({ id: "t_docs", tags: ["docs"] })),
    ]);
    store.getState().setStatusFilter("all");
    store.getState().setSidebarScope("vault");
    store.getState().setTagFilters(["bug", "docs"], ["wontfix"]);
    expect(selectFilteredThreads(store.getState()).map((s) => s.thread.id)).toEqual([
      "t_bug",
      "t_docs",
    ]);
  });

  it("keeps selectedTags and excludedTags disjoint", () => {
    const store = createParleyStore();
    store.getState().setSelectedTags(["bug", "docs"]);
    store.getState().setExcludedTags(["bug"]);
    expect(store.getState().selectedTags).toEqual(["docs"]);
    expect(store.getState().excludedTags).toEqual(["bug"]);

    store.getState().setTagFilters(["bug"], ["bug", "wontfix"]);
    expect(store.getState().selectedTags).toEqual(["bug"]);
    expect(store.getState().excludedTags).toEqual(["wontfix"]);
  });
});
