namespace Parley.Pty;

/// <summary>
/// Contract for cross-platform OS pseudo-terminal sessions (ConPTY on Windows, openpty on Unix).
/// Concrete OS implementations arrive in Phase 2.
/// </summary>
public interface IPtySession : IAsyncDisposable
{
    string SessionId { get; }
    string VaultId { get; }
    string Label { get; }
    string WorkingDirectory { get; }
    int Columns { get; }
    int Rows { get; }
    bool IsRunning { get; }
    int? ExitCode { get; }
    DateTimeOffset CreatedAtUtc { get; }

    ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default);
    ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default);
    void Resize(int columns, int rows);
}

public interface IPtyManager : IAsyncDisposable
{
    IReadOnlyList<IPtySession> ListSessions(string? vaultId = null);
    IPtySession? GetSession(string sessionId);
    Task<IPtySession> CreateSessionAsync(
        string vaultId,
        string workingDirectory,
        string? shellOrCommand,
        string? label,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken cancellationToken = default);
    Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}

public sealed class NullPtyManager : IPtyManager
{
    public IReadOnlyList<IPtySession> ListSessions(string? vaultId = null) => [];

    public IPtySession? GetSession(string sessionId) => null;

    public Task<IPtySession> CreateSessionAsync(
        string vaultId,
        string workingDirectory,
        string? shellOrCommand,
        string? label,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OS PTY host is scheduled for Phase 2.");

    public Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
