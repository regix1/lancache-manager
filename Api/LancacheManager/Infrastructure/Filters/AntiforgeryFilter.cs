// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LancacheManager.Infrastructure.Filters;

/// <summary>
/// Refuses a request that changes something unless it carries the antiforgery token
/// <see cref="Security.AntiforgeryToken"/> handed the browser, so a cookie on its own is never enough
/// to act.
///
/// Registered once for every controller rather than as an attribute on each route, because an
/// attribute per route is a hole the first time somebody forgets one. Being an MVC filter is also what
/// keeps it away from the SignalR hubs: their own negotiate call is a POST, and it never reaches this.
///
/// The framework ships [AutoValidateAntiforgeryToken] for the same job, but it resolves a filter that
/// only AddControllersWithViews registers and this application calls AddControllers, so wiring it up
/// would mean pulling in the whole view stack for one type. The check itself is still the framework's.
/// </summary>
public class AntiforgeryFilter : IAsyncAuthorizationFilter
{
    private readonly IAntiforgery _antiforgery;
    private readonly ILogger<AntiforgeryFilter> _logger;

    public AntiforgeryFilter(
        IAntiforgery antiforgery,
        ILogger<AntiforgeryFilter> logger)
    {
        _antiforgery = antiforgery;
        _logger = logger;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        // The routes that prove their caller with the installation's API key opt out with
        // [IgnoreAntiforgeryToken]. Two of them accept a session as well, and ask that caller for the
        // token themselves, because the opt-out is per route and cannot tell the two apart
        // (Controllers/SetupController.cs, RequireApiKeyAsync).
        if (context.Filters.OfType<IgnoreAntiforgeryTokenAttribute>().Any())
        {
            return;
        }

        // A read changes nothing, so it needs nothing, which is what keeps this off the great majority
        // of the traffic.
        var method = context.HttpContext.Request.Method;
        if (ChangesNothing(method))
        {
            return;
        }

        try
        {
            await _antiforgery.ValidateRequestAsync(context.HttpContext);
        }
        catch (AntiforgeryValidationException ex)
        {
            // The framework's own category is silenced in both appsettings files, so without this a
            // rejection leaves no server-side trace at all. The reason only, not the stack.
            _logger.LogWarning(
                "Antiforgery validation refused {Method} {Path}: {Reason}",
                method,
                context.HttpContext.Request.Path,
                ex.Message);

            context.Result = new BadRequestObjectResult(new ErrorResponse
            {
                Error = Security.AntiforgeryToken.MissingTokenMessage,
                StageKey = Security.AntiforgeryToken.MissingTokenStageKey
            });
        }
    }

    /// <summary>Whether a request with this method only reads.</summary>
    internal static bool ChangesNothing(string method)
        => HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
            || HttpMethods.IsTrace(method);
}
