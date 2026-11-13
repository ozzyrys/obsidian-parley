namespace Parley.Server;

public sealed record ParleyServerOptions(
    string AppDataRoot,
    int Port = 0,
    string? FixedToken = null,
    TimeSpan? IdleTimeout = null,
    bool AutoInstallSkills = false)
{
    public TimeSpan EffectiveIdleTimeout => IdleTimeout ?? TimeSpan.FromSeconds(60);
}
