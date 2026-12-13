namespace Parley.Pty;

/// <summary>
/// Merges the inherited user environment with deterministic daemon context variables so
/// spawned PTYs can call back into the daemon without manual flags.
/// </summary>
public static class EnvironmentBuilder
{
    private const string DaemonUrlVariable = "PARLEY_DAEMON_URL";
    private const string DaemonTokenVariable = "PARLEY_DAEMON_TOKEN";
    private const string VaultIdVariable = "PARLEY_VAULT_ID";
    private const string VaultRootVariable = "PARLEY_VAULT_ROOT";
    private const string SessionIdVariable = "PARLEY_PTY_SESSION_ID";
    private const string AppDataDirVariable = "PARLEY_APPDATA_DIR";

    public static Dictionary<string, string> Build(
        string vaultId,
        string sessionId,
        string vaultRoot,
        string daemonUrl,
        string daemonToken,
        string? appDataRoot = null)
    {
        // NIT-PTY-1: Unix environments are case-sensitive (PATH and Path are distinct keys);
        // Windows environment names are case-insensitive.
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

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

        // Vault-scoped daemon state (runtime.json, registry, batches) lives under
        // <vault>/.parley/daemon; parley CLI calls from these PTYs must resolve the
        // same root, so export it the same way the plugin's spawn path does.
        if (!string.IsNullOrWhiteSpace(appDataRoot))
        {
            environment[AppDataDirVariable] = appDataRoot;
        }

        var basePath = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var existingPath = environment.GetValueOrDefault("PATH");
        environment["PATH"] = string.IsNullOrEmpty(existingPath)
            ? basePath
            : string.Concat(basePath, Path.PathSeparator, existingPath);

        return environment;
    }

    /// <summary>Serializes the environment as a Windows process environment block (double-null terminated).</summary>
    public static string ToWindowsEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var builder = new System.Text.StringBuilder();

        foreach (var (key, value) in environment)
        {
            builder.Append(key).Append('=').Append(value).Append('\0');
        }

        builder.Append('\0');
        return builder.ToString();
    }
}
