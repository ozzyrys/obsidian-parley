using System.Text.Json.Serialization;

namespace Parley.Core.Models;

public sealed record RuntimeLockInfo
{
    // required: a lockfile missing protocol_version must fail deserialization (caught and
    // treated as ABSENT) so the CLI matches the plugin's strict parseRuntimeLock contract.
    [JsonPropertyName("protocol_version")]
    public required int ProtocolVersion { get; init; }

    [JsonPropertyName("binary_version")]
    public required string BinaryVersion { get; init; }

    [JsonPropertyName("pid")]
    public required int Pid { get; init; }

    [JsonPropertyName("host")]
    public required string Host { get; init; }

    [JsonPropertyName("port")]
    public required int Port { get; init; }

    [JsonPropertyName("token")]
    public required string Token { get; init; }

    [JsonPropertyName("started_at_utc")]
    public required DateTimeOffset StartedAtUtc { get; init; }
}

public sealed record VaultRegistrationEntry
{
    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("canonical_path")]
    public required string CanonicalPath { get; init; }

    [JsonPropertyName("obsidian_app_id")]
    public string? ObsidianAppId { get; init; }

    [JsonPropertyName("storage_mode")]
    public StorageMode StorageMode { get; init; } = StorageMode.VaultHiddenFolder;

    [JsonPropertyName("updated_at_utc")]
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record VaultRegistryDocument
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("vaults")]
    public required IReadOnlyList<VaultRegistrationEntry> Vaults { get; init; }
}

public sealed record HealthResponse
{
    [JsonPropertyName("protocol_version")]
    public int ProtocolVersion { get; init; } = 1;

    [JsonPropertyName("binary_version")]
    public required string BinaryVersion { get; init; }

    [JsonPropertyName("pid")]
    public required int Pid { get; init; }

    [JsonPropertyName("uptime_sec")]
    public required long UptimeSec { get; init; }

    [JsonPropertyName("active_pty_count")]
    public required int ActivePtyCount { get; init; }
}

public sealed record RegisterVaultRequest
{
    [JsonPropertyName("vault_path")]
    public required string VaultPath { get; init; }

    [JsonPropertyName("obsidian_app_id")]
    public string? ObsidianAppId { get; init; }

    [JsonPropertyName("storage_mode")]
    public StorageMode? StorageMode { get; init; }
}

public sealed record CreateThreadRequest
{
    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("anchor")]
    public ThreadAnchor? Anchor { get; init; }

    [JsonPropertyName("quote")]
    public string? Quote { get; init; }

    [JsonPropertyName("prefix")]
    public string? Prefix { get; init; }

    [JsonPropertyName("suffix")]
    public string? Suffix { get; init; }

    [JsonPropertyName("line_hint")]
    public int? LineHint { get; init; }

    [JsonPropertyName("author_role")]
    public AuthorRole AuthorRole { get; init; } = AuthorRole.User;

    [JsonPropertyName("author_name")]
    public string AuthorName { get; init; } = "user";

    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("pending_state")]
    public PendingState PendingState { get; init; } = PendingState.Draft;

    [JsonPropertyName("suggested_replacement")]
    public string? SuggestedReplacement { get; init; }

    [JsonPropertyName("notify_user")]
    public bool NotifyUser { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}

public sealed record AddCommentRequest
{
    [JsonPropertyName("author_role")]
    public AuthorRole AuthorRole { get; init; } = AuthorRole.User;

    [JsonPropertyName("author_name")]
    public string AuthorName { get; init; } = "user";

    [JsonPropertyName("body")]
    public required string Body { get; init; }

    [JsonPropertyName("pending_state")]
    public PendingState? PendingState { get; init; }

    [JsonPropertyName("notify_user")]
    public bool NotifyUser { get; init; }
}

public sealed record UpdateCommentRequest
{
    [JsonPropertyName("body")]
    public required string Body { get; init; }
}

public sealed record AddSuggestionRequest
{
    [JsonPropertyName("author_name")]
    public string AuthorName { get; init; } = "agent";

    [JsonPropertyName("replacement_text")]
    public required string ReplacementText { get; init; }

    [JsonPropertyName("body")]
    public string? Body { get; init; }
}

public sealed record SuggestionDecisionRequest
{
    [JsonPropertyName("action")]
    public required string Action { get; init; } // "accept" | "reject"

    [JsonPropertyName("already_applied_in_editor")]
    public bool AlreadyAppliedInEditor { get; init; }

    [JsonPropertyName("applied_start_offset")]
    public int? AppliedStartOffset { get; init; }

    [JsonPropertyName("applied_end_offset")]
    public int? AppliedEndOffset { get; init; }

    [JsonPropertyName("document_text")]
    public string? DocumentText { get; init; }
}

public sealed record ResolveThreadRequest
{
    [JsonPropertyName("resolved")]
    public required bool Resolved { get; init; }

    [JsonPropertyName("author_role")]
    public AuthorRole AuthorRole { get; init; } = AuthorRole.User;

    [JsonPropertyName("author_name")]
    public string? AuthorName { get; init; }

    [JsonPropertyName("closing_body")]
    public string? ClosingBody { get; init; }
}

public sealed record ReanchorThreadRequest
{
    [JsonPropertyName("anchor")]
    public required ThreadAnchor Anchor { get; init; }
}

public sealed record ReconcileBufferRequest
{
    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("document_text")]
    public required string DocumentText { get; init; }
}

public sealed record RenameFileRequest
{
    [JsonPropertyName("old_path")]
    public required string OldPath { get; init; }

    [JsonPropertyName("new_path")]
    public required string NewPath { get; init; }
}

public sealed record CreateBatchRequest
{
    [JsonPropertyName("thread_ids")]
    public required IReadOnlyList<string> ThreadIds { get; init; }

    [JsonPropertyName("target_pty_session_id")]
    public string? TargetPtySessionId { get; init; }

    [JsonPropertyName("auto_submit")]
    public bool AutoSubmit { get; init; } = true;
}

public sealed record ReviewBatchItem
{
    [JsonPropertyName("thread_id")]
    public required string ThreadId { get; init; }

    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("thread")]
    public required CommentThread Thread { get; init; }

    [JsonPropertyName("surrounding_context")]
    public string? SurroundingContext { get; init; }

    [JsonPropertyName("context_start_line")]
    public int? ContextStartLine { get; init; }

    [JsonPropertyName("context_end_line")]
    public int? ContextEndLine { get; init; }

    [JsonPropertyName("annotated_image_path")]
    public string? AnnotatedImagePath { get; init; }

    [JsonPropertyName("cropped_image_path")]
    public string? CroppedImagePath { get; init; }
}

public sealed record ReviewBatchManifest
{
    [JsonPropertyName("batch_id")]
    public required string BatchId { get; init; }

    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("vault_root")]
    public required string VaultRoot { get; init; }

    [JsonPropertyName("target_pty_session_id")]
    public string? TargetPtySessionId { get; init; }

    [JsonPropertyName("handoff_prompt")]
    public required string HandoffPrompt { get; init; }

    [JsonPropertyName("created_at_utc")]
    public required DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<ReviewBatchItem> Items { get; init; }
}

public sealed record ThreadSummaryDto
{
    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("thread")]
    public required CommentThread Thread { get; init; }

    [JsonPropertyName("surrounding_context")]
    public string? SurroundingContext { get; init; }

    [JsonPropertyName("context_start_line")]
    public int? ContextStartLine { get; init; }

    [JsonPropertyName("context_end_line")]
    public int? ContextEndLine { get; init; }

    [JsonPropertyName("target_pty_session_id")]
    public string? TargetPtySessionId { get; init; }
}

public sealed record SetThreadUnreadRequest
{
    [JsonPropertyName("unread")]
    public required bool Unread { get; init; }
}

public sealed record SetThreadTagsRequest
{
    [JsonPropertyName("tags")]
    public required IReadOnlyList<string> Tags { get; init; }
}

public sealed record SkillTargetStatusDto
{
    [JsonPropertyName("agent")]
    public required string Agent { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("installed")]
    public bool Installed { get; init; }

    [JsonPropertyName("installed_version")]
    public string? InstalledVersion { get; init; }

    [JsonPropertyName("up_to_date")]
    public bool UpToDate { get; init; }
}

public sealed record SkillInstallStatusDto
{
    [JsonPropertyName("binary_version")]
    public required string BinaryVersion { get; init; }

    [JsonPropertyName("targets")]
    public required IReadOnlyList<SkillTargetStatusDto> Targets { get; init; }
}

public sealed record DomainEventEnvelope
{
    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    [JsonPropertyName("timestamp_utc")]
    public required DateTimeOffset TimestampUtc { get; init; }

    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("event")]
    public required string Event { get; init; }

    [JsonPropertyName("file_path")]
    public string? FilePath { get; init; }

    [JsonPropertyName("thread_id")]
    public string? ThreadId { get; init; }

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; init; }

    [JsonPropertyName("payload")]
    public System.Text.Json.JsonElement? Payload { get; init; }
}

public sealed record BatchDispatchedPayload
{
    [JsonPropertyName("batch_id")]
    public required string BatchId { get; init; }

    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("target_pty_session_id")]
    public string? TargetPtySessionId { get; init; }

    [JsonPropertyName("thread_count")]
    public required int ThreadCount { get; init; }

    [JsonPropertyName("thread_ids")]
    public required IReadOnlyList<string> ThreadIds { get; init; }

    [JsonPropertyName("files")]
    public required IReadOnlyList<string> Files { get; init; }

    [JsonPropertyName("created_at_utc")]
    public required DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record QuestionAskedPayload
{
    [JsonPropertyName("thread_id")]
    public required string ThreadId { get; init; }

    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("author_name")]
    public required string AuthorName { get; init; }

    [JsonPropertyName("preview")]
    public required string Preview { get; init; }
}

/// <summary>
/// Payload of the per-connection "hello" envelope. Carries the daemon incarnation id so clients can
/// detect a restarted daemon (new port/token, seq ring reset) and replay from the new ring start.
/// </summary>
public sealed record HelloPayload
{
    [JsonPropertyName("instance_id")]
    public required string InstanceId { get; init; }
}

public sealed record ErrorResponse
{
    [JsonPropertyName("error")]
    public required string Error { get; init; }

    [JsonPropertyName("code")]
    public required string Code { get; init; }
}
