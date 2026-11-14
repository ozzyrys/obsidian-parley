using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Parley.Core;
using Parley.Core.Serialization;
using Parley.Server;

namespace Parley.Cli.Mcp;

public static class ParleyMcpServer
{
    private static readonly JsonSerializerOptions ToolJsonOptions = BuildToolJsonOptions();

    public static async Task<int> RunCliAsync(
        string[] args,
        TextWriter stderr,
        CliEnvironmentOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stderr);

        string? vaultArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--vault":
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ParleyValidationException("Option '--vault' requires a value.");
                    }

                    i++;
                    vaultArg = args[i];
                    break;
                }

                case "--help":
                case "-h":
                case "help":
                    await stderr.WriteLineAsync("Usage: parley mcp [--vault <id-or-path>]".AsMemory(), ct).ConfigureAwait(false);
                    return 0;
                default:
                    throw new ParleyValidationException($"Unknown option '{arg}' for 'parley mcp'.");
            }
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        await using ParleyMcpEventMonitor monitor = new(client, vaultId);
        monitor.Start();

        await RunHostAsync(
            client,
            vaultId,
            monitor,
            static mcpBuilder => mcpBuilder.WithStdioServerTransport(),
            ct).ConfigureAwait(false);

        return 0;
    }

    public static async Task RunOnStreamsAsync(
        Stream input,
        Stream output,
        CliEnvironmentOptions? options,
        string? explicitVaultArg,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(explicitVaultArg, ct).ConfigureAwait(false);

        await using ParleyMcpEventMonitor monitor = new(client, vaultId);
        monitor.Start();

        await RunHostAsync(
            client,
            vaultId,
            monitor,
            mcpBuilder => mcpBuilder.WithStreamServerTransport(input, output),
            ct).ConfigureAwait(false);
    }

    private static async Task RunHostAsync(
        DaemonClient client,
        string vaultId,
        ParleyMcpEventMonitor monitor,
        Action<IMcpServerBuilder> configureTransport,
        CancellationToken ct)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true
        });

        builder.Logging.ClearProviders();

        ParleyMcpSessionContext sessionContext = new(client, vaultId, monitor);
        builder.Services.AddSingleton(sessionContext);
        builder.Services.AddSingleton(monitor);
        builder.Services.AddSingleton<ParleyMcpTools>();

        var mcpBuilder = builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new()
                {
                    Name = "parley",
                    Version = ParleyServerApp.GetBinaryVersion()
                };
                o.Capabilities = new()
                {
                    Resources = new()
                    {
                        Subscribe = true
                    }
                };
            })
            .WithTools<ParleyMcpTools>(ToolJsonOptions)
            .WithListResourcesHandler((ctx, token) =>
            {
                Resource latestResource = new()
                {
                    Uri = ParleyMcpEventMonitor.LatestBatchResourceUri,
                    Name = "Latest Review Batch",
                    Description = "Latest dispatched review batch summary in the active Obsidian vault, regardless of target (PTY session or headless).",
                    MimeType = "application/json"
                };

                return ValueTask.FromResult(new ListResourcesResult
                {
                    Resources = [latestResource]
                });
            })
            .WithReadResourceHandler((ctx, token) =>
            {
                var uri = ctx.Params?.Uri;

                if (string.IsNullOrWhiteSpace(uri) || !string.Equals(uri, ParleyMcpEventMonitor.LatestBatchResourceUri, StringComparison.Ordinal))
                {
                    throw new McpProtocolException($"Unknown resource URI '{uri}'.", McpErrorCode.ResourceNotFound);
                }

                var latest = monitor.LatestBatch;
                var json = latest is not null
                    ? JsonSerializer.Serialize(latest, ParleyJsonContext.Compact.BatchDispatchedPayload)
                    : JsonSerializer.Serialize(new LatestBatchEmptyDto { BatchId = null }, ParleyMcpJsonContext.Compact.LatestBatchEmptyDto);

                return ValueTask.FromResult(new ReadResourceResult
                {
                    Contents =
                    [
                        new TextResourceContents
                        {
                            Uri = ParleyMcpEventMonitor.LatestBatchResourceUri,
                            MimeType = "application/json",
                            Text = json
                        }
                    ]
                });
            })
            .WithSubscribeToResourcesHandler((ctx, token) =>
            {
                var uri = ctx.Params?.Uri;

                if (string.IsNullOrWhiteSpace(uri) || !string.Equals(uri, ParleyMcpEventMonitor.LatestBatchResourceUri, StringComparison.Ordinal))
                {
                    throw new McpProtocolException($"Unknown resource URI '{uri}'.", McpErrorCode.ResourceNotFound);
                }

                monitor.SubscribeResource(uri, ctx.Server);
                return ValueTask.FromResult(new EmptyResult());
            })
            .WithUnsubscribeFromResourcesHandler((ctx, token) =>
            {
                var uri = ctx.Params?.Uri;

                if (!string.IsNullOrWhiteSpace(uri))
                {
                    monitor.UnsubscribeResource(uri);
                }

                return ValueTask.FromResult(new EmptyResult());
            });

        configureTransport(mcpBuilder);

        using var host = builder.Build();
        await host.RunAsync(ct).ConfigureAwait(false);
    }

    private static JsonSerializerOptions BuildToolJsonOptions()
    {
        // Mirrors McpJsonUtilities.DefaultOptions settings (ModelContextProtocol v2.4.0) — the SDK singleton is
        // read-only and its internal JsonContext resolver is not accessible, so build an equivalent instance
        // with Parley source-generated contexts prepended for tool parameter/result POCOs.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            PropertyNameCaseInsensitive = true
        };

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.Converters.Add(new JsonStringEnumConverter());
        }

        options.TypeInfoResolverChain.Insert(0, ParleyMcpJsonContext.Default);
        options.TypeInfoResolverChain.Insert(1, ParleyJsonContext.Default);

        return options;
    }
}
