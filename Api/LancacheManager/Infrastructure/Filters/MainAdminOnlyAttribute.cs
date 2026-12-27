using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LancacheManager.Infrastructure.Filters;

/// <summary>
/// Lets only the main administrator reach a route while sign-in is on. The routes that carry it end
/// everybody's sessions or the main administrator's own logins, which another administrator may not do.
/// While sign-in is off nobody has an account, so everybody passes.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class MainAdminOnlyAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        IntegrationCaller caller = await IntegrationLease.ResolveCallerAsync(context.HttpContext);
        if (caller.AuthenticationEnabled && !caller.OwnsInstallation)
            IntegrationLease.Refuse("main-owner-required");
    }
}
