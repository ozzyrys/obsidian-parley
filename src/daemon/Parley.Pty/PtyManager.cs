using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Parley.Core.Paths;
using Parley.Pty.Unix;
using Parley.Pty.Windows;

namespace Parley.Pty;

public sealed class PtyManager(Func<string>? daemonUrlProvider = null, string? daemonToken = null) : IPtyManager
{
    private readonly ConcurrentDictionary<string, IPtySession> sessions = new(StringComparer.Ordinal);

    public event Action<IPtySession>? SessionStateChanged;

    public IReadOnlyList<IPtySession> ListSessions(string? vaultId = null)
    {
        var source = string.IsNullOrWhiteSpace(vaultId)
            ? sessions.Values
            : sessions.Values.Where(s => s.VaultId == vaultId);

        return [.. source];
    }

    public IPtySession? GetSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return sessions.TryGetValue(sessionId, out var session) ? session : null;
    }

    public Task<IPtySession> CreateSessionAsync(
        string vaultId,
        string vaultRoot,
        string workingDirectory,
        string? shellOrCommand,
        string? label,
        int columns,
        int rows,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultId);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);

        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"Working directory '{workingDirectory}' does not exist.");
        }
        var sessionId = IdGenerator.NewPtySessionId();
        var resolvedUrl = daemonUrlProvider?.Invoke() ?? "http://127.0.0.1";
        var environment = EnvironmentBuilder.Build(vaultId, sessionId, vaultRoot, resolvedUrl, daemonToken ?? string.Empty);

        if (environmentOverrides is not null)
        {
            foreach (var (key, value) in environmentOverrides)
            {
                environment[key] = value;
            }
        }

        IPtySession session;

        if (OperatingSystem.IsWindows())
        {
            session = CreateWindowsSession(sessionId, vaultId, label, workingDirectory, shellOrCommand, columns, rows, environment, OnSessionStateChanged);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            session = CreateUnixSession(sessionId, vaultId, label, workingDirectory, shellOrCommand, columns, rows, environment, OnSessionStateChanged);
        }
        else
        {
            throw new PlatformNotSupportedException("PTY hosting is not supported on this platform.");
        }

        sessions[sessionId] = session;
        SessionStateChanged?.Invoke(session);
        return Task.FromResult(session);
    }

    public async Task<bool> TerminateSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (!sessions.TryRemove(sessionId, out var session))
        {
            return false;
        }

        await session.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        IPtySession[] all = [.. sessions.Values];

        List<Exception>? errors = null;
        foreach (var session in all)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }

        sessions.Clear();
        if (errors is not null)
        {
            throw new AggregateException("Disposing PTY sessions failed.", errors);
        }
    }

    private void OnSessionStateChanged(IPtySession session) => SessionStateChanged?.Invoke(session);

    [SupportedOSPlatform("windows")]
    private static IPtySession CreateWindowsSession(
        string sessionId,
        string vaultId,
        string? label,
        string workingDirectory,
        string? shellOrCommand,
        int columns,
        int rows,
        Dictionary<string, string> environment,
        Action<IPtySession> onStateChanged)
    {
        var commandLine = ResolveDefaultCommandLine(shellOrCommand, workingDirectory, environment);

        return new ConPtySession(
            sessionId,
            vaultId,
            label ?? "terminal",
            workingDirectory,
            commandLine,
            columns,
            rows,
            environment,
            onStateChanged);
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("osx")]
    private static IPtySession CreateUnixSession(
        string sessionId,
        string vaultId,
        string? label,
        string workingDirectory,
        string? shellOrCommand,
        int columns,
        int rows,
        Dictionary<string, string> environment,
        Action<IPtySession> onStateChanged)
    {
        var argv = ResolveDefaultArgv(shellOrCommand);

        return new PosixPtySession(
            sessionId,
            vaultId,
            label ?? "terminal",
            workingDirectory,
            argv,
            columns,
            rows,
            environment,
            onStateChanged);
    }

    internal static string ResolveDefaultCommandLine(string? shellOrCommand, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        string commandLine;
        if (!string.IsNullOrWhiteSpace(shellOrCommand))
        {
            commandLine = shellOrCommand.Trim();
        }
        else if (FindExecutable("pwsh.exe", workingDirectory, environment) is string pwsh)
        {
            commandLine = $"\"{pwsh}\" -NoLogo";
        }
        else if (FindExecutable("powershell.exe", workingDirectory, environment) is string powershell)
        {
            commandLine = $"\"{powershell}\" -NoLogo";
        }
        else
        {
            commandLine = environment.TryGetValue("ComSpec", out var comSpec)
                ? $"\"{comSpec}\""
                : "cmd.exe";
        }

        string command;
        string arguments;
        var quoteEnd = commandLine.IndexOf('"', 1);
        if (commandLine[0] == '"' && quoteEnd > 0)
        {
            command = commandLine[1..quoteEnd];
            arguments = commandLine[(quoteEnd + 1)..];
        }
        else if (File.Exists(Path.Combine(workingDirectory, commandLine)))
        {
            command = commandLine;
            arguments = string.Empty;
        }
        else
        {
            var argumentStart = commandLine.IndexOfAny([' ', '\t']);
            command = argumentStart < 0 ? commandLine : commandLine[..argumentStart];
            arguments = argumentStart < 0 ? string.Empty : commandLine[argumentStart..];
        }

        var executable = FindExecutable(command, workingDirectory, environment);
        if (executable is null)
        {
            return commandLine;
        }

        var extension = Path.GetExtension(executable);
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var commandInterpreter = environment.TryGetValue("ComSpec", out var comSpec)
                ? comSpec
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            return $"\"{commandInterpreter}\" /d /s /c \"\"{executable}\"{arguments}\"";
        }

        return $"\"{executable}\"{arguments}";
    }

    internal static string[] ResolveDefaultArgv(string? shellOrCommand)
    {
        if (!string.IsNullOrWhiteSpace(shellOrCommand))
        {
            return SplitCommandLine(shellOrCommand);
        }

        var shell = Environment.GetEnvironmentVariable("SHELL");

        if (!string.IsNullOrWhiteSpace(shell) && File.Exists(shell))
        {
            return [shell, "-l"];
        }

        return ["/bin/sh", "-l"];
    }

    private static string[] SplitCommandLine(string commandLine)
    {
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;

        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (c == ' ' && !quoted)
            {
                if (current.Length > 0)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            arguments.Add(current.ToString());
        }

        return [.. arguments];
    }

    private static string? FindExecutable(string name, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        var extensions = Path.HasExtension(name)
            ? [string.Empty]
            : (environment.TryGetValue("PATHEXT", out var pathExt) ? pathExt : ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (Path.IsPathRooted(name) || name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return FindInDirectory(workingDirectory);
        }

        var executable = FindInDirectory(workingDirectory);
        if (executable is not null)
        {
            return executable;
        }

        if (environment.TryGetValue("PATH", out var path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                executable = FindInDirectory(directory.Trim('"'));
                if (executable is not null)
                {
                    return executable;
                }
            }
        }

        return null;

        string? FindInDirectory(string directory)
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(workingDirectory, directory, name + extension);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            return null;
        }
    }
}
