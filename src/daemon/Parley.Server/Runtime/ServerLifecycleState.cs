using Parley.Server.Models;

namespace Parley.Server.Runtime;

/// <summary>
/// Seeded from <see cref="ParleyServerOptions"/>
/// (the CLI --lifecycle flag) at startup; UI /v1/events connections carrying lifecycle=&lt;mode&gt;
/// update it live (last UI connection wins). The idle monitor re-reads <see cref="Mode"/>
/// on every tick.
/// </summary>
public sealed class ServerLifecycleState(Lifecycle initialMode)
{
    private volatile Lifecycle mode = initialMode;

    public Lifecycle Mode => mode;

    public void SetMode(Lifecycle newMode) => mode = newMode;
}