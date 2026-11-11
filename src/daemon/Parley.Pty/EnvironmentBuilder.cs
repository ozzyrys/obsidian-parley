namespace Parley.Pty;

/// <summary>
/// Merges the inherited user environment with deterministic daemon context variables so
/// spawned PTYs can call back into the daemon without manual flags.
/// </summary>
public static class EnvironmentBuilder
{
    public const string DaemonUrlVariable = "PARLEY_DAEMON_URL";
    public const string DaemonTokenVariable = "PARLEY_DAEMON_TOKEN";
    public const string VaultIdVariable = "PARLEY_VAULT_ID";
    public const string VaultRootVariable = "PARLEY_VAULT_ROOT";
    public const string SessionIdVariable = "PARLEY_PTY_SESSION_ID";

    public static Dictionary<string, string> Build(
        string vaultId,
        string sessionId,
        string vaultRoot,
        string daemonUrl,
        string daemonToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
        }

        environment["TERM"] = "xterm-256color";
        environment["COLORTERM"] = "truecolor";
        environment[DaemonUrlVariable] = daemonUrl;
        environment[DaemonTokenVariable] = daemonToken;
        environment[VaultIdVariable] = vaultId;
        environment[VaultRootVariable] = vaultRoot;
        environment[SessionIdVariable] = sessionId;

        string basePath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        string? existingPath = environment.TryGetValue("PATH", out string? pathValue) ? pathValue : null;
        environment["PATH"] = string.IsNullOrEmpty(existingPath)
            ? basePath
            : string.Concat(basePath, Path.PathSeparator, existingPath);

        return environment;
    }

    /// <summary>Serializes the environment as a Windows process environment block (double-null terminated).</summary>
    public static string ToWindowsEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var builder = new System.Text.StringBuilder();

        foreach ((string key, string value) in environment)
        {
            builder.Append(key).Append('=').Append(value).Append('\0');
        }

        builder.Append('\0');
        return builder.ToString();
    }
}
