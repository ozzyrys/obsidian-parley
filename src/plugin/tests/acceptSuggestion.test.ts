import { describe, expect, it } from "vitest";
import type {
  CommentThread,
  SuggestionDecisionRequestDto,
  ThreadSummaryDto,
} from "../src/protocol";
import {
  acceptThreadSuggestion,
  rejectThreadSuggestion,
  SuggestionConflictError,
  type OpenEditorHandle,
} from "../src/anchors/acceptSuggestion";

class FakeEditor implements OpenEditorHandle {
  replacements: Array<{ from: number; to: number; insertText: string }> = [];

  constructor(private text: string) {}

  getDocText(): string {
    return this.text;
  }

  replaceRange(from: number, to: number, insertText: string): void {
    this.replacements.push({ from, to, insertText });
    this.text = this.text.slice(0, from) + insertText + this.text.slice(to);
  }
}

class FakeClient {
  calls: Array<{
    vaultId: string;
    threadId: string;
    suggestionId: string;
    payload: SuggestionDecisionRequestDto;
  }> = [];

  async decideSuggestion(
    vaultId: string,
    threadId: string,
    suggestionId: string,
    payload: SuggestionDecisionRequestDto,
  ): Promise<ThreadSummaryDto> {
    this.calls.push({ vaultId, threadId, suggestionId, payload });
    return makeSummary();
  }
}

function makeSummary(): ThreadSummaryDto {
  return {
    file_path: "notes/a.md",
    thread: makeMarkdownThread(),
    surrounding_context: null,
    context_start_line: null,
    context_end_line: null,
  };
}

function makeMarkdownThread(overrides: Partial<CommentThread> = {}): CommentThread {
  return {
    id: "thr_1",
    status: "open",
    pending_state: "idle",
    active_batch_id: null,
    unread: false,
    created_at: "2026-01-01T00:00:00Z",
    updated_at: "2026-01-01T00:00:00Z",
    resolved_at: null,
    anchor: {
      kind: "markdown_text",
      status: "attached",
      exact: "hello",
      current_text: "hello",
      prefix: "",
      suffix: " world",
      start_offset: 0,
      end_offset: 5,
      start_line: 1,
      end_line: 1,
    },
    messages: [],
    suggestion: {
      id: "sug_1",
      source_message_id: null,
      old_text: "hello",
      replacement_text: "goodbye",
      status: "pending",
      created_at: "2026-01-01T00:00:00Z",
      resolved_at: null,
    },
    ...overrides,
  };
}

describe("acceptThreadSuggestion", () => {
  it("applies an exact anchor match through the editor and reports it as applied", async () => {
    const editor = new FakeEditor("hello world");
    const client = new FakeClient();
    const thread = makeMarkdownThread({
      suggestion: {
        id: "sug_1",
        source_message_id: null,
        old_text: "hello",
        replacement_text: "good\r\nbye",
        status: "pending",
        created_at: "2026-01-01T00:00:00Z",
        resolved_at: null,
      },
    });

    const result = await acceptThreadSuggestion({
      vaultId: "vault_1",
      filePath: "notes/a.md",
      thread,
      client,
      findOpenEditor: () => editor,
    });

    expect(editor.replacements).toEqual([{ from: 0, to: 5, insertText: "good\nbye" }]);
    expect(client.calls).toHaveLength(1);
    const call = client.calls[0] as {
      vaultId: string;
      threadId: string;
      suggestionId: string;
      payload: SuggestionDecisionRequestDto;
    };
    expect(call.vaultId).toBe("vault_1");
    expect(call.threadId).toBe("thr_1");
    expect(call.suggestionId).toBe("sug_1");
    expect(call.payload).toEqual({
      action: "accept",
      already_applied_in_editor: true,
      applied_start_offset: 0,
      document_text: "good\nbye world",
    });
    expect(result.thread.id).toBe("thr_1");
  });

  it("recovers a shifted offset when the user typed before reconciliation", async () => {
    const editor = new FakeEditor("XXXXXXXX hello world");
    const client = new FakeClient();

    await acceptThreadSuggestion({
      vaultId: "vault_1",
      filePath: "notes/a.md",
      thread: makeMarkdownThread(),
      client,
      findOpenEditor: () => editor,
    });

    expect(editor.replacements).toEqual([{ from: 9, to: 14, insertText: "goodbye" }]);
    const call = client.calls[0] as { payload: SuggestionDecisionRequestDto };
    expect(call.payload.applied_start_offset).toBe(9);
    expect(call.payload.document_text).toBe("XXXXXXXX goodbye world");
  });

  it("aborts without mutating the buffer when old text no longer matches", async () => {
    const editor = new FakeEditor("completely different content");
    const client = new FakeClient();

    await expect(
      acceptThreadSuggestion({
        vaultId: "vault_1",
        filePath: "notes/a.md",
        thread: makeMarkdownThread(),
        client,
        findOpenEditor: () => editor,
      }),
    ).rejects.toThrow(SuggestionConflictError);

    expect(editor.replacements).toEqual([]);
    expect(client.calls).toEqual([]);
    expect(editor.getDocText()).toBe("completely different content");
  });

  it("delegates to the daemon when the file is not open in any editor", async () => {
    const client = new FakeClient();

    await acceptThreadSuggestion({
      vaultId: "vault_1",
      filePath: "notes/a.md",
      thread: makeMarkdownThread(),
      client,
      findOpenEditor: () => null,
    });

    expect(client.calls).toHaveLength(1);
    const call = client.calls[0] as { payload: SuggestionDecisionRequestDto };
    expect(call.payload.action).toBe("accept");
    expect(call.payload.already_applied_in_editor).toBe(false);
    expect(call.payload.applied_start_offset).toBeUndefined();
    expect(call.payload.document_text).toBeUndefined();
  });

  it("rejects by posting a reject decision without touching any editor", async () => {
    const client = new FakeClient();

    await rejectThreadSuggestion({
      vaultId: "vault_1",
      thread: makeMarkdownThread(),
      client,
    });

    expect(client.calls).toHaveLength(1);
    const call = client.calls[0] as { payload: SuggestionDecisionRequestDto };
    expect(call.payload).toEqual({ action: "reject" });
  });
});
