namespace Parley.Pty;

/// <summary>
/// Contract for cross-platform OS pseudo-terminal sessions (ConPTY on Windows, openpty on Unix).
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

    /// <summary>
    /// UTC time of the most recent output byte written into the session's ring buffer, or
    /// null when no output has arrived yet. Rough liveness signal only: per-session
    /// granularity, shell noise included.
    /// </summary>
    DateTimeOffset? LastOutputUtc { get; }

    /// <summary>Signals disposal or child exit before the remaining native output is drained.</summary>
    CancellationToken Stopping { get; }

    ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default);
    ValueTask InjectPromptAsync(string promptText, bool autoSubmit, CancellationToken cancellationToken = default);
    void Resize(int columns, int rows);

    /// <summary>
    /// Sends a named signal to the session process ("SIGINT", "SIGTERM", "SIGHUP").
    /// Windows ConPTY maps SIGINT to an injected Ctrl-C byte; Unix delivers it to the process group.
    /// </summary>
    void SendSignal(string signalName);

    /// <summary>
    /// Subscribes to live PTY output. The snapshot is captured under the ring-buffer lock at subscribe time,
    /// so replayed bytes and live chunks are strictly ordered with no gap or duplication.
    /// <paramref name="onExited"/> fires exactly once after the final output chunk.
    /// Disposing the returned handle unsubscribes.
    /// </summary>
    IDisposable SubscribeOutput(Action<ReadOnlyMemory<byte>> onOutput, Action<int>? onExited, out byte[] replaySnapshot);
}

public interface IPtyManager : IAsyncDisposable
{
    IReadOnlyList<IPtySession> ListSessions(string? vaultId = null);
    IPtySession? GetSession(string sessionId);
    Task<IPtySession> CreateSessionAsync(
        string vaultId,
        string vaultRoot,
        string workingDirectory,
        string? shellOrCommand,
        string? label,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken cancellationToken = default);
    Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>Raised after a session is created (started) and again when it exits.</summary>
    event Action<IPtySession>? SessionStateChanged;
}
