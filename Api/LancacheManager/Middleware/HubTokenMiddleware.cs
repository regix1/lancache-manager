// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Security;

namespace LancacheManager.Middleware;

/// <summary>
/// Lets a live connection open only with the token of the session it runs as. A browser sends the
/// session cookie along for a page on another port of the same host, and such a page may open a web
/// socket without asking first. It cannot read the token, because GET /api/auth/hub-token answers
/// only pages this app allows. A request without a session goes on to the authorization check, which
/// refuses it.
/// </summary>
public sealed class HubTokenMiddleware
{
    /// <summary>What the token is protected for (<see cref="ProtectedSessionIds"/>).</summary>
    public const string Purpose = "hub-token";

    /// <summary>
    /// Header the page sends the token in. The Authorization header stays free for a proxy in front of the
    /// app that asks for a password of its own.
    /// </summary>
    public const string HeaderName = "X-Hub-Token";

    private readonly RequestDelegate _next;

    public HubTokenMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, ProtectedSessionIds sessionIds)
    {
        if (context.Request.Path.StartsWithSegments("/hubs") && context.GetUserSession() is { } session)
        {
            // A browser can set no header on a web socket or an event stream, so there SignalR puts the token
            // into the address.
            string? token = context.Request.Headers[HeaderName].FirstOrDefault()
                ?? context.Request.Query["access_token"].FirstOrDefault();
            if (!sessionIds.Read(Purpose, token).Contains(session.Id))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        await _next(context);
    }
}
