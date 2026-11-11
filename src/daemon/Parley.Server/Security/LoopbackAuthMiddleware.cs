using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Parley.Core.Models;
using Parley.Core.Serialization;

namespace Parley.Server.Security;

public sealed class LoopbackAuthMiddleware
{
    public const string AllowedOrigin = "app://obsidian.md";
    public const string WebSocketSubProtocol = "parley.v1";
    public const string SelectedWsProtocolItemKey = "Parley.SelectedWsProtocol";

    private const string BearerHeaderPrefix = "Bearer ";
    private const string WsBearerProtocolPrefix = "bearer.";

    private readonly RequestDelegate next;
    private readonly byte[] expectedTokenUtf8;

    public LoopbackAuthMiddleware(RequestDelegate next, string bearerToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerToken);
        this.next = next;
        expectedTokenUtf8 = Encoding.UTF8.GetBytes(bearerToken);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Origin", out var originValues) && originValues.Count > 0)
        {
            if (originValues.Count != 1 || !string.Equals(originValues[0], AllowedOrigin, StringComparison.Ordinal))
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "Disallowed Origin header.",
                    "forbidden_origin").ConfigureAwait(false);

                return;
            }
        }

        var candidateToken = ExtractBearerToken(context, out var hasWsSubProtocol);

        if (candidateToken is null || !ConstantTimeEqualsUtf8(candidateToken))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "Missing or invalid bearer token.",
                "unauthorized").ConfigureAwait(false);

            return;
        }

        if (hasWsSubProtocol)
        {
            context.Items[SelectedWsProtocolItemKey] = WebSocketSubProtocol;
        }

        await next(context).ConfigureAwait(false);
    }

    private static string? ExtractBearerToken(HttpContext context, out bool hasWsSubProtocol)
    {
        hasWsSubProtocol = false;

        if (context.Request.Headers.TryGetValue("Authorization", out var authValues) &&
            authValues is [{ } authHeader] &&
            authHeader.StartsWith(BearerHeaderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader.AsSpan(BearerHeaderPrefix.Length).Trim().ToString();

            if (token.Length > 0)
            {
                return token;
            }
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            return null;
        }

        var protocols = context.WebSockets.WebSocketRequestedProtocols;
        var sawParleyV1 = false;
        string? wsToken = null;

        foreach (var p in protocols)
        {
            var protocol = p.Trim();

            if (string.Equals(protocol, WebSocketSubProtocol, StringComparison.Ordinal))
            {
                sawParleyV1 = true;
            }
            else if (protocol.StartsWith(WsBearerProtocolPrefix, StringComparison.Ordinal))
            {
                wsToken = protocol[WsBearerProtocolPrefix.Length..];
            }
        }

        if (!sawParleyV1 || string.IsNullOrEmpty(wsToken))
        {
            return null;
        }

        hasWsSubProtocol = true;

        return wsToken;
    }

    private bool ConstantTimeEqualsUtf8(string candidate)
    {
        var maxByteCount = Encoding.UTF8.GetMaxByteCount(candidate.Length);

        if (maxByteCount > 1024)
        {
            return false;
        }

        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(maxByteCount, 1));

        try
        {
            var written = Encoding.UTF8.GetBytes(candidate.AsSpan(), rented.AsSpan());

            return CryptographicOperations.FixedTimeEquals(rented.AsSpan(0, written), expectedTokenUtf8.AsSpan());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rented.AsSpan(0, Math.Min(rented.Length, maxByteCount)));
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string message,
        string code)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        ErrorResponse payload = new()
        {
            Error = message,
            Code = code
        };

        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            payload,
            ParleyJsonContext.Compact.ErrorResponse,
            context.RequestAborted).ConfigureAwait(false);
    }
}
