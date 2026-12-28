// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Middleware;

namespace LancacheManager.Infrastructure.Extensions;

/// <summary>
/// Outbound HTTP send helper that turns unreachable-host failures into keyed 503 responses.
/// </summary>
public static class HttpClientExtensions
{
    public const string HostUnreachableStageKey = "errors.http.hostUnreachable";

    /// <summary>
    /// Sends <paramref name="request"/> and converts transport failures without an HTTP status or
    /// client-owned timeouts into a <see cref="ServiceUnavailableException"/> naming the failed host.
    /// Caller cancellations and HTTP error responses pass through unchanged.
    /// </summary>
    public static async Task<HttpResponseMessage> SendToHostAsync(
        this HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: null }
            || (ex is OperationCanceledException { InnerException: TimeoutException } && !cancellationToken.IsCancellationRequested))
        {
            // .NET updates RequestUri to the redirect target before throwing, so read the host here.
            string host = request.RequestUri!.Host;
            throw new ServiceUnavailableException($"Could not reach {host}.", ex)
            {
                StageKey = HostUnreachableStageKey,
                Context = new Dictionary<string, object?> { ["host"] = host }
            };
        }
    }
}
