export type AnchorStatus = "attached" | "drifted" | "orphaned";

export interface MarkdownTextAnchor {
  readonly kind: "markdown_text";
  readonly status: AnchorStatus;
  readonly exact: string;
  readonly current_text: string;
  readonly prefix: string;
  readonly suffix: string;
  readonly start_line: number;
  readonly end_line: number;
  readonly start_offset: number;
  readonly end_offset: number;
}

export interface ExcalidrawElementsAnchor {
  readonly kind: "excalidraw_elements";
  readonly status: AnchorStatus;
  readonly element_ids: readonly string[];
  readonly fallback_bounds: {
    readonly x: number;
    readonly y: number;
    readonly w: number;
    readonly h: number;
  };
  readonly text_preview?: string | null;
}

export interface ImageRegionAnchor {
  readonly kind: "image_region";
  readonly status: AnchorStatus;
  readonly x: number;
  readonly y: number;
  readonly w: number;
  readonly h: number;
}

export interface FileAnchor {
  readonly kind: "file";
  readonly status: AnchorStatus;
}

export type ThreadAnchor =
  | MarkdownTextAnchor
  | ExcalidrawElementsAnchor
  | ImageRegionAnchor
  | FileAnchor;

export type ThreadStatus = "open" | "resolved";
export type PendingState = "draft" | "pending_agent" | "idle";
export type AuthorRole = "user" | "agent";
export type SuggestionStatus = "pending" | "accepted" | "rejected";

export interface ThreadMessage {
  readonly id: string;
  readonly role: AuthorRole;
  readonly author_name: string;
  readonly body: string;
  readonly delivery_state: "draft" | "sent" | "delivered";
  readonly batch_id: string | null;
  readonly created_at: string;
}

export interface DiffSpan {
  readonly kind: "equal" | "delete" | "insert";
  readonly text: string;
}

export interface ThreadSuggestion {
  readonly id: string;
  readonly source_message_id: string | null;
  readonly old_text: string;
  readonly replacement_text: string;
  readonly status: SuggestionStatus;
  readonly diff_spans?: readonly DiffSpan[];
  readonly created_at: string;
  readonly resolved_at: string | null;
}

export interface CommentThread {
  readonly id: string;
  readonly status: ThreadStatus;
  readonly pending_state: PendingState;
  readonly active_batch_id: string | null;
  readonly unread: boolean;
  readonly created_at: string;
  readonly updated_at: string;
  readonly resolved_at: string | null;
  readonly anchor: ThreadAnchor;
  readonly messages: readonly ThreadMessage[];
  readonly suggestion: ThreadSuggestion | null;
}

export interface RuntimeLockInfo {
  readonly protocol_version: number;
  readonly binary_version: string;
  readonly pid: number;
  readonly host: string;
  readonly port: number;
  readonly token: string;
  readonly started_at_utc: string;
}


export interface HealthResponseDto {
  readonly protocol_version: number;
  readonly binary_version: string;
  readonly pid: number;
  readonly uptime_sec: number;
  readonly active_pty_count: number;
}

export interface RegisterVaultResponseDto {
  readonly vault_id: string;
  readonly canonical_path: string;
  readonly obsidian_app_id: string | null;
  readonly storage_mode: "external_app_data" | "vault_hidden_folder" | "adjacent_sidecar";
  readonly updated_at_utc: string;
}

export interface CreateThreadPayload {
  readonly file_path: string;
  readonly anchor?: ThreadAnchor;
  readonly quote?: string;
  readonly prefix?: string;
  readonly suffix?: string;
  readonly line_hint?: number;
  readonly body: string;
  readonly author_name?: string;
  readonly pending_state?: PendingState;
}

export interface FileThreadsDocumentDto {
  readonly schema_version: number;
  readonly file_path: string;
  readonly file_sha256: string | null;
  readonly updated_at: string;
  readonly threads: readonly CommentThread[];
}

export interface ReviewBatchItemDto {
  readonly thread_id: string;
  readonly file_path: string;
  readonly thread: CommentThread;
  readonly surrounding_context: string | null;
  readonly context_start_line: number | null;
  readonly context_end_line: number | null;
  readonly annotated_image_path: string | null;
  readonly cropped_image_path: string | null;
}

export interface ReviewBatchManifestDto {
  readonly batch_id: string;
  readonly vault_id: string;
  readonly vault_root: string;
  readonly target_pty_session_id: string | null;
  readonly handoff_prompt: string;
  readonly created_at_utc: string;
  readonly items: readonly ReviewBatchItemDto[];
}

export interface DomainEventEnvelopeDto {
  readonly seq: number;
  readonly timestamp_utc: string;
  readonly vault_id: string;
  readonly event: string;
  readonly file_path: string | null;
  readonly thread_id: string | null;
  readonly batch_id: string | null;
}

export function normalizeVaultPath(rawPath: string): string {
  const normalized = rawPath.replace(/\\/g, "/").replace(/^\/+/, "").normalize("NFC");
  if (normalized.length === 0) {
    throw new Error("Vault relative path must not be empty.");
  }
  const segments = normalized.split("/");
  for (const segment of segments) {
    if (segment === "." || segment === ".." || segment.length === 0) {
      throw new Error(`Invalid vault relative path: '${rawPath}'`);
    }
  }
  return normalized;
}
