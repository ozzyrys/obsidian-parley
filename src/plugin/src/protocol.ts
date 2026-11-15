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
  /** Initial comment; omitted to create an empty thread (first message is drafted in the card). */
  readonly body?: string;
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

export interface ThreadSummaryDto {
  readonly file_path: string;
  readonly thread: CommentThread;
  readonly surrounding_context: string | null;
  readonly context_start_line: number | null;
  readonly context_end_line: number | null;
}

export interface AddCommentRequestDto {
  readonly author_role?: AuthorRole;
  readonly author_name?: string;
  readonly body: string;
  readonly pending_state?: PendingState | null;
}

export interface SuggestionDecisionRequestDto {
  readonly action: "accept" | "reject";
  readonly already_applied_in_editor?: boolean;
  readonly applied_start_offset?: number | null;
  readonly document_text?: string | null;
}

export interface ResolveThreadRequestDto {
  readonly resolved: boolean;
  readonly author_role?: AuthorRole;
  readonly author_name?: string | null;
  readonly closing_body?: string | null;
}

export interface ReanchorThreadRequestDto {
  readonly anchor: ThreadAnchor;
}

export interface ReconcileBufferRequestDto {
  readonly file_path: string;
  readonly document_text: string;
}

export interface SetThreadUnreadRequestDto {
  readonly unread: boolean;
}

export interface SkillTargetStatusDto {
  readonly agent: string;
  readonly path: string;
  readonly installed: boolean;
  readonly installed_version: string | null;
  readonly up_to_date: boolean;
}

export interface SkillInstallStatusDto {
  readonly binary_version: string;
  readonly targets: readonly SkillTargetStatusDto[];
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

export interface PtySessionInfoDto {
  readonly session_id: string;
  readonly vault_id: string;
  readonly label: string;
  readonly working_directory: string;
  readonly columns: number;
  readonly rows: number;
  readonly is_running: boolean;
  readonly exit_code: number | null;
  readonly created_at_utc: string;
}

export interface CreatePtySessionRequestDto {
  readonly vault_id: string;
  readonly working_directory?: string | null;
  readonly command?: string | null;
  readonly label?: string | null;
  readonly columns?: number;
  readonly rows?: number;
}

export interface InjectPtyPromptRequestDto {
  readonly prompt_text: string;
  readonly auto_submit?: boolean;
}

export interface OkStatusResponseDto {
  readonly ok: boolean;
}

export interface PtySessionChangedPayloadDto {
  readonly session_id: string;
  readonly state: "started" | "exited";
  readonly exit_code?: number | null;
}

export interface BatchDispatchedPayloadDto {
  readonly batch_id: string;
  readonly vault_id: string;
  readonly target_pty_session_id: string | null;
  readonly thread_count: number;
  readonly thread_ids: readonly string[];
  readonly files: readonly string[];
  readonly created_at_utc: string;
}

export interface QuestionAskedPayloadDto {
  readonly thread_id: string;
  readonly file_path: string;
  readonly author_name: string;
  readonly preview: string;
}

export interface DomainEventEnvelopeDto {
  readonly seq: number;
  readonly timestamp_utc: string;
  readonly vault_id: string;
  readonly event: string;
  readonly file_path?: string | null;
  readonly thread_id?: string | null;
  readonly batch_id?: string | null;
  readonly payload?: unknown;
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
