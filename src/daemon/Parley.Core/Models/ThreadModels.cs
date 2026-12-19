using System.Text.Json.Serialization;

namespace Parley.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<StorageMode>))]
public enum StorageMode
{
    [JsonStringEnumMemberName("external_app_data")]
    ExternalAppData,

    [JsonStringEnumMemberName("vault_hidden_folder")]
    VaultHiddenFolder,

    [JsonStringEnumMemberName("adjacent_sidecar")]
    AdjacentSidecar
}

[JsonConverter(typeof(JsonStringEnumConverter<AnchorStatus>))]
public enum AnchorStatus
{
    [JsonStringEnumMemberName("attached")]
    Attached,

    [JsonStringEnumMemberName("drifted")]
    Drifted,

    [JsonStringEnumMemberName("orphaned")]
    Orphaned
}

[JsonConverter(typeof(JsonStringEnumConverter<ThreadStatus>))]
public enum ThreadStatus
{
    [JsonStringEnumMemberName("open")]
    Open,

    [JsonStringEnumMemberName("resolved")]
    Resolved
}

[JsonConverter(typeof(JsonStringEnumConverter<PendingState>))]
public enum PendingState
{
    [JsonStringEnumMemberName("draft")]
    Draft,

    [JsonStringEnumMemberName("pending_agent")]
    PendingAgent,

    [JsonStringEnumMemberName("idle")]
    Idle
}

[JsonConverter(typeof(JsonStringEnumConverter<AuthorRole>))]
public enum AuthorRole
{
    [JsonStringEnumMemberName("user")]
    User,

    [JsonStringEnumMemberName("agent")]
    Agent
}

[JsonConverter(typeof(JsonStringEnumConverter<DeliveryState>))]
public enum DeliveryState
{
    [JsonStringEnumMemberName("draft")]
    Draft,

    [JsonStringEnumMemberName("sent")]
    Sent,

    [JsonStringEnumMemberName("delivered")]
    Delivered
}

[JsonConverter(typeof(JsonStringEnumConverter<SuggestionStatus>))]
public enum SuggestionStatus
{
    [JsonStringEnumMemberName("pending")]
    Pending,

    [JsonStringEnumMemberName("accepted")]
    Accepted,

    [JsonStringEnumMemberName("rejected")]
    Rejected
}

[JsonConverter(typeof(JsonStringEnumConverter<DiffSpanKind>))]
public enum DiffSpanKind
{
    [JsonStringEnumMemberName("equal")]
    Equal,

    [JsonStringEnumMemberName("delete")]
    Delete,

    [JsonStringEnumMemberName("insert")]
    Insert
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(MarkdownTextAnchor), "markdown_text")]
[JsonDerivedType(typeof(ExcalidrawElementsAnchor), "excalidraw_elements")]
[JsonDerivedType(typeof(ImageRegionAnchor), "image_region")]
[JsonDerivedType(typeof(FileAnchor), "file")]
public abstract record ThreadAnchor
{
    [JsonPropertyName("status")]
    public required AnchorStatus Status { get; init; }
}

public sealed record MarkdownTextAnchor : ThreadAnchor
{
    [JsonPropertyName("exact")]
    public required string Exact { get; init; }

    [JsonPropertyName("current_text")]
    public required string CurrentText { get; init; }

    [JsonPropertyName("prefix")]
    public required string Prefix { get; init; }

    [JsonPropertyName("suffix")]
    public required string Suffix { get; init; }

    [JsonPropertyName("start_line")]
    public required int StartLine { get; init; }

    [JsonPropertyName("end_line")]
    public required int EndLine { get; init; }

    [JsonPropertyName("start_offset")]
    public required int StartOffset { get; init; }

    [JsonPropertyName("end_offset")]
    public required int EndOffset { get; init; }
}

public sealed record BoundingBox
{
    [JsonPropertyName("x")]
    public required double X { get; init; }

    [JsonPropertyName("y")]
    public required double Y { get; init; }

    [JsonPropertyName("w")]
    public required double W { get; init; }

    [JsonPropertyName("h")]
    public required double H { get; init; }
}

public sealed record ExcalidrawElementsAnchor : ThreadAnchor
{
    [JsonPropertyName("element_ids")]
    public required IReadOnlyList<string> ElementIds { get; init; }

    [JsonPropertyName("fallback_bounds")]
    public required BoundingBox FallbackBounds { get; init; }

    [JsonPropertyName("text_preview")]
    public string? TextPreview { get; init; }
}

public sealed record ImageRegionAnchor : ThreadAnchor
{
    [JsonPropertyName("x")]
    public required double X { get; init; }

    [JsonPropertyName("y")]
    public required double Y { get; init; }

    [JsonPropertyName("w")]
    public required double W { get; init; }

    [JsonPropertyName("h")]
    public required double H { get; init; }
}

public sealed record FileAnchor : ThreadAnchor;

public sealed record ThreadMessage
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("role")]
    public required AuthorRole Role { get; init; }

    [JsonPropertyName("author_name")]
    public required string AuthorName { get; init; }

    [JsonPropertyName("body")]
    public required string Body { get; init; }

    [JsonPropertyName("delivery_state")]
    public required DeliveryState DeliveryState { get; init; }

    [JsonPropertyName("batch_id")]
    public string? BatchId { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record DiffSpan
{
    [JsonPropertyName("kind")]
    public required DiffSpanKind Kind { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

public sealed record ThreadSuggestion
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("source_message_id")]
    public string? SourceMessageId { get; init; }

    [JsonPropertyName("old_text")]
    public required string OldText { get; init; }

    [JsonPropertyName("replacement_text")]
    public required string ReplacementText { get; init; }

    [JsonPropertyName("status")]
    public required SuggestionStatus Status { get; init; }

    [JsonPropertyName("diff_spans")]
    public IReadOnlyList<DiffSpan>? DiffSpans { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("resolved_at")]
    public DateTimeOffset? ResolvedAt { get; init; }
}

public sealed record CommentThread
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("status")]
    public required ThreadStatus Status { get; init; }

    [JsonPropertyName("pending_state")]
    public required PendingState PendingState { get; init; }

    [JsonPropertyName("active_batch_id")]
    public string? ActiveBatchId { get; init; }

    [JsonPropertyName("unread")]
    public bool Unread { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    [JsonPropertyName("resolved_at")]
    public DateTimeOffset? ResolvedAt { get; init; }

    [JsonPropertyName("anchor")]
    public required ThreadAnchor Anchor { get; init; }

    [JsonPropertyName("messages")]
    public required IReadOnlyList<ThreadMessage> Messages { get; init; }

    [JsonPropertyName("suggestion")]
    public ThreadSuggestion? Suggestion { get; init; }
}

public sealed record FileThreadsDocument
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("file_sha256")]
    public string? FileSha256 { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("threads")]
    public required IReadOnlyList<CommentThread> Threads { get; init; }
}
