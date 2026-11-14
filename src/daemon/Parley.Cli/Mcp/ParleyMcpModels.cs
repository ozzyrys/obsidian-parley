using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Parley.Cli.Mcp;

public sealed record LatestBatchEmptyDto
{
    [JsonPropertyName("batch_id")]
    public string? BatchId { get; init; }
}

public sealed record AskQuestionResultDto
{
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("thread_id")]
    public required string ThreadId { get; init; }

    [JsonPropertyName("file_path")]
    public string? FilePath { get; init; }

    [JsonPropertyName("user_reply")]
    public string? UserReply { get; init; }

    [JsonPropertyName("reply_message")]
    public JsonElement? ReplyMessage { get; init; }

    [JsonPropertyName("thread")]
    public JsonElement? Thread { get; init; }
}

public sealed record RequestReviewItemInput
{
    [JsonPropertyName("thread_id")]
    [Description("Existing markdown_text thread ID to attach the suggestion to. Mutually exclusive with file_path + quote.")]
    public string? ThreadId { get; init; }

    [JsonPropertyName("file_path")]
    [Description("Vault-relative markdown file path when creating a new suggestion thread.")]
    public string? FilePath { get; init; }

    [JsonPropertyName("quote")]
    [Description("Exact anchored markdown substring to replace when creating a new thread.")]
    public string? Quote { get; init; }

    [JsonPropertyName("prefix")]
    [Description("Optional context immediately preceding quote to disambiguate duplicate occurrences.")]
    public string? Prefix { get; init; }

    [JsonPropertyName("suffix")]
    [Description("Optional context immediately following quote to disambiguate duplicate occurrences.")]
    public string? Suffix { get; init; }

    [JsonPropertyName("line_hint")]
    [Description("Optional 1-based line number hint when creating a new thread.")]
    public int? LineHint { get; init; }

    [JsonPropertyName("replacement_text")]
    [Description("Exact replacement text for the anchored quote span.")]
    public string? ReplacementText { get; init; }

    [JsonPropertyName("rationale")]
    [Description("Optional rationale comment explaining the suggested edit.")]
    public string? Rationale { get; init; }
}

public sealed record RequestReviewItemOutcomeDto
{
    [JsonPropertyName("thread_id")]
    public required string ThreadId { get; init; }

    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    [JsonPropertyName("suggestion_id")]
    public required string SuggestionId { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("user_feedback")]
    public required IReadOnlyList<string> UserFeedback { get; init; }
}

public sealed record RequestReviewResultDto
{
    [JsonPropertyName("accepted")]
    public required int Accepted { get; init; }

    [JsonPropertyName("rejected")]
    public required int Rejected { get; init; }

    [JsonPropertyName("counter_feedback_count")]
    public required int CounterFeedbackCount { get; init; }

    [JsonPropertyName("user_feedback")]
    public required IReadOnlyList<string> UserFeedback { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<RequestReviewItemOutcomeDto> Items { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(LatestBatchEmptyDto))]
[JsonSerializable(typeof(AskQuestionResultDto))]
[JsonSerializable(typeof(RequestReviewItemInput))]
[JsonSerializable(typeof(IReadOnlyList<RequestReviewItemInput>))]
[JsonSerializable(typeof(RequestReviewItemInput[]))]
[JsonSerializable(typeof(List<RequestReviewItemInput>))]
[JsonSerializable(typeof(RequestReviewItemOutcomeDto))]
[JsonSerializable(typeof(IReadOnlyList<RequestReviewItemOutcomeDto>))]
[JsonSerializable(typeof(RequestReviewResultDto))]
public partial class ParleyMcpJsonContext : JsonSerializerContext
{
    public static ParleyMcpJsonContext Compact { get; } = new(new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    });
}
