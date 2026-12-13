using System.Text.Json.Serialization;

namespace Parley.Server.Models;

public sealed record PtySessionInfoDto
{
    [JsonPropertyName("session_id")]
    public required string SessionId { get; init; }

    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("working_directory")]
    public required string WorkingDirectory { get; init; }

    [JsonPropertyName("columns")]
    public required int Columns { get; init; }

    [JsonPropertyName("rows")]
    public required int Rows { get; init; }

    [JsonPropertyName("is_running")]
    public required bool IsRunning { get; init; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }

    [JsonPropertyName("created_at_utc")]
    public required DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("last_output_utc")]
    public DateTimeOffset? LastOutputUtc { get; init; }
}

public sealed record OkStatusResponse
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }
}

public sealed record CreatePtySessionRequest
{
    [JsonPropertyName("vault_id")]
    public required string VaultId { get; init; }

    [JsonPropertyName("working_directory")]
    public string? WorkingDirectory { get; init; }

    [JsonPropertyName("command")]
    public string? Command { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("columns")]
    public int Columns { get; init; } = 80;

    [JsonPropertyName("rows")]
    public int Rows { get; init; } = 24;
}

public sealed record InjectPtyPromptRequest
{
    [JsonPropertyName("prompt_text")]
    public required string PromptText { get; init; }

    [JsonPropertyName("auto_submit")]
    public bool AutoSubmit { get; init; }
}

/// <summary>Control payload carried after the PTY WebSocket's 0x01 opcode.</summary>
public sealed record PtyControlFrame
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("cols"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Cols { get; init; }

    [JsonPropertyName("rows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Rows { get; init; }

    [JsonPropertyName("signal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Signal { get; init; }

    [JsonPropertyName("bytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Bytes { get; init; }

    [JsonPropertyName("buffered_bytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BufferedBytes { get; init; }

    [JsonPropertyName("exit_code"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(PtySessionInfoDto))]
[JsonSerializable(typeof(IReadOnlyList<PtySessionInfoDto>))]
[JsonSerializable(typeof(OkStatusResponse))]
[JsonSerializable(typeof(CreatePtySessionRequest))]
[JsonSerializable(typeof(InjectPtyPromptRequest))]
[JsonSerializable(typeof(PtyControlFrame))]
internal partial class ParleyServerJsonContext : JsonSerializerContext
{
    public static ParleyServerJsonContext Compact { get; } = new(new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    });
}
