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
}

public sealed record OkStatusResponse
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(PtySessionInfoDto))]
[JsonSerializable(typeof(IReadOnlyList<PtySessionInfoDto>))]
[JsonSerializable(typeof(OkStatusResponse))]
internal partial class ParleyServerJsonContext : JsonSerializerContext;
