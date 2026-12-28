// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LancacheManager.Infrastructure.Filters;

/// <summary>
/// Refuses a change whose session ended while its body was still on the way. The session is checked when the
/// headers arrive, and a caller can hold the body back for hours after that. An action filter runs once the
/// body is read, so this asks again directly before the action and answers like any request that comes too late.
///
/// Registered once for every controller, as <see cref="AntiforgeryFilter"/> is. The public routes are left out:
/// a browser whose session ended still has to sign in and out, and the setup routes compare the API key, which
/// they read after the body.
/// </summary>
public sealed class LiveSessionFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!AntiforgeryFilter.ChangesNothing(context.HttpContext.Request.Method)
            && !context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()
            && !await IsLiveAsync(context.HttpContext))
        {
            context.Result = new ChallengeResult();
            return;
        }

        await next();
    }

    /// <summary>
    /// Whether the session this request came with still counts. An action asks this again when it waited for
    /// another server before its change. With sign-in off everybody may change everything, so the answer is yes.
    /// </summary>
    internal static async Task<bool> IsLiveAsync(HttpContext context)
    {
        SessionService sessions = context.RequestServices.GetRequiredService<SessionService>();
        if (!sessions.IsAuthenticationEnabled())
        {
            return true;
        }

        // The session everybody shares while sign-in is off gives no right once sign-in was switched on.
        UserSession? live = await sessions.GetLiveSessionAsync(context.GetRequiredSessionId());
        return live is not null and not { SessionType: SessionType.Admin, AccountId: null };
    }
}
