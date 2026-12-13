namespace Parley.Server.Models;

/// <summary>
/// How the daemon decides to stop itself while UI (Obsidian) clients are absent:
/// <list type="bullet">
/// <item><term>Kill</term><description>Stop after the idle timeout elapses without a UI client, regardless of in-flight agent work.</description></item>
/// <item><term>Drain</term><description>Stay alive while any vault has pending_agent threads; stop after the idle timeout once none remain, or after a hard cap regardless of pending work.</description></item>
/// <item><term>Persistent</term><description>Stop only when there is no active HTTP request, no WebSocket, and no running PTY session for the idle timeout (legacy behavior).</description></item>
/// </list>
/// </summary>
public enum Lifecycle
{
    Kill,
    Drain,
    Persistent
}

public static class LifecycleParsing
{
    public const string ValidValues = "kill, drain, persistent";

    public static bool TryParse(string? value, out Lifecycle mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "kill":
                mode = Lifecycle.Kill;
                return true;
            case "drain":
                mode = Lifecycle.Drain;
                return true;
            case "persistent":
                mode = Lifecycle.Persistent;
                return true;
            default:
                mode = Lifecycle.Persistent;
                return false;
        }
    }
}