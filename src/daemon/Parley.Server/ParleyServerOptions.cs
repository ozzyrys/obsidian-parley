namespace Parley.Server;

public sealed record ParleyServerOptions(
    string AppDataRoot,
    int Port = 0,
    string? FixedToken = null,
    TimeSpan? IdleTimeout = null)
{
    public TimeSpan EffectiveIdleTimeout => IdleTimeout ?? TimeSpan.FromMinutes(15);
}
