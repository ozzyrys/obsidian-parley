namespace Parley.Server.Models;

public sealed record ParleyServerOptions(
    string AppDataRoot,
    int Port = 0,
    string? FixedToken = null,
    TimeSpan? IdleTimeout = null,
    bool AutoInstallSkills = false,
    Lifecycle LifecycleMode = Lifecycle.Persistent)
{
    public TimeSpan EffectiveIdleTimeout => IdleTimeout ?? TimeSpan.FromSeconds(60);
}
