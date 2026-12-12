using System.Net;
using System.Net.Sockets;
using System.Text;
using Parley.Cli;
using Parley.Core.Paths;
using Xunit;

namespace Parley.Daemon.IntegrationTests;

/// <summary>
/// Slice 1 (§SEC-3 / §MIN-CLI-1): DaemonClient.TryConnectViaLockfileAsync must enforce the shared
/// runtime.json contract (loopback host, port 1..65535, non-whitespace token, protocol_version 1),
/// treat any violation as an ABSENT lock (graceful daemon_unreachable, never a crash or a redirect),
/// and gate /v1/health on a parseable HealthResponse with protocol_version 1.
/// </summary>
public sealed class ParleyCliLockfileValidationTests : IDisposable
{
    private readonly string tempRoot;
    private readonly string appDataRoot;
    private readonly string vaultRoot;

    public ParleyCliLockfileValidationTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"parley_lockfile_it_{Guid.NewGuid():N}");
        appDataRoot = Path.Combine(tempRoot, "appdata");
        vaultRoot = Path.Combine(tempRoot, "vault");

        Directory.CreateDirectory(appDataRoot);
        Directory.CreateDirectory(vaultRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup on Windows.
        }
    }

    public static TheoryData<string, string> MalformedLockfileCases()
    {
        var cases = new TheoryData<string, string>
        {
            { "empty host", LockJson(host: "") },
            { "non-loopback host", LockJson(host: "evil.example.com") },
            { "ipv6 loopback host (not in contract allowlist)", LockJson(host: "::1") },
            { "zero port", LockJson(port: 0) },
            { "port above 65535", LockJson(port: 70000) },
            { "empty token", LockJson(token: "") },
            { "whitespace-only token", LockJson(token: "   ") },
            { "protocol_version 2", LockJson(protocolVersion: 2) },
            { "missing protocol_version", """{"binary_version":"0.0.0-test","pid":4242,"host":"127.0.0.1","port":4310,"token":"test-token","started_at_utc":"2026-12-12T00:00:00Z"}""" },
            { "host casing outside strict contract (LOCALHOST)", LockJson(host: "LOCALHOST") },
            { "malformed JSON", """{"protocol_version":1,"binary_version": broken""" },
            { "JSON null", "null" },
            { "JSON array", """[{"host":"127.0.0.1","port":4310,"token":"t"}]""" }
        };

        return cases;
    }

    [Theory]
    [MemberData(nameof(MalformedLockfileCases))]
    public async Task MalformedLockfile_TreatedAsAbsent_GracefulDaemonUnreachable(string label, string lockJson)
    {
        var runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(appDataRoot);
        await File.WriteAllTextAsync(runtimeJsonPath, lockJson);

        var (exitCode, stdout, stderr) = await RunCliAsync(["thread", "list", "--vault", "v_test"]);

        Assert.True(exitCode != 0, $"Case '{label}': expected non-zero exit code.");
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("daemon_unreachable", stderr, StringComparison.Ordinal);
        Assert.Contains(runtimeJsonPath, stderr, StringComparison.Ordinal);
        // No raw serializer/URI exceptions may escape the graceful path.
        Assert.DoesNotContain("UriFormatException", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonException", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthGate_WrongProtocolVersion_FailsGracefully()
    {
        var (exitCode, _, stderr) = await RunCliAgainstFakeHealthAsync(
            """{"protocol_version":2,"binary_version":"0.0.0-test","pid":4242,"uptime_sec":1,"active_pty_count":0}""");

        Assert.True(exitCode != 0);
        Assert.Contains("daemon_unreachable", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthGate_NonJsonBody_FailsGracefully()
    {
        var (exitCode, _, stderr) = await RunCliAgainstFakeHealthAsync("this is not json");

        Assert.True(exitCode != 0);
        Assert.Contains("daemon_unreachable", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthGate_ValidProtocolVersionBody_PassesLockfileValidation()
    {
        // The fake only serves /v1/health, so the subsequent threads API call 404s — but the error
        // must come from that call (http_error), proving lockfile + health validation passed.
        var (exitCode, _, stderr) = await RunCliAgainstFakeHealthAsync(
            """{"protocol_version":1,"binary_version":"0.0.0-test","pid":4242,"uptime_sec":1,"active_pty_count":0}""");

        Assert.True(exitCode != 0);
        Assert.DoesNotContain("daemon_unreachable", stderr, StringComparison.Ordinal);
        Assert.Contains("http_error", stderr, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAgainstFakeHealthAsync(string healthResponseBody)
    {
        var port = GetFreeTcpPort();
        var runtimeJsonPath = ParleyPaths.GetRuntimeLockPath(appDataRoot);
        await File.WriteAllTextAsync(runtimeJsonPath, LockJson(port: port));

        HttpListener listener = new();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        using CancellationTokenSource cts = new();
        var serveTask = Task.Run(() => ServeHealthAsync(listener, healthResponseBody, cts.Token));

        try
        {
            return await RunCliAsync(["thread", "list", "--vault", "v_test"]);
        }
        finally
        {
            cts.Cancel();
            listener.Close();

            try
            {
                await serveTask;
            }
            catch
            {
                // Listener closed mid-request during teardown.
            }
        }
    }

    private static async Task ServeHealthAsync(HttpListener listener, string healthResponseBody, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Listener closed mid-shutdown or unexpected failure; stop serving rather than spin.
                break;
            }

            try
            {
                if (string.Equals(context.Request.Url?.AbsolutePath, "/v1/health", StringComparison.Ordinal))
                {
                    byte[] body = Encoding.UTF8.GetBytes(healthResponseBody);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
                }
                else
                {
                    context.Response.StatusCode = 404;
                }
            }
            catch
            {
                // Client went away before the response was written.
            }
            finally
            {
                context.Response.Close();
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string LockJson(string host = "127.0.0.1", int port = 4310, string token = "test-token", int protocolVersion = 1)
        => $$"""{"protocol_version":{{protocolVersion}},"binary_version":"0.0.0-test","pid":4242,"host":"{{host}}","port":{{port}},"token":"{{token}}","started_at_utc":"2026-12-12T00:00:00Z"}""";

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(string[] args)
    {
        using StringWriter stdout = new();
        using StringWriter stderr = new();
        CliEnvironmentOptions options = new()
        {
            AppDataRoot = appDataRoot,
            WorkingDirectory = vaultRoot,
            AllowAutoSpawnDaemon = false
        };

        var exitCode = await CliRunner.RunAsync(args, stdout, stderr, options, CancellationToken.None);

        return (exitCode, stdout.ToString(), stderr.ToString());
    }
}