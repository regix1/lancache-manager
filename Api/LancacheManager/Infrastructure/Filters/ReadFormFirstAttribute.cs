// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using Microsoft.AspNetCore.Mvc.Filters;

namespace LancacheManager.Infrastructure.Filters;

/// <summary>
/// Reads the form of a request before MVC binds it. MVC turns every failed read of a form into a 400 with the
/// framework's own text, so a form over the size limit would never reach the 413 of
/// <see cref="Middleware.GlobalExceptionMiddleware"/>. A JSON body needs no such filter: its read error passes
/// through MVC.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadFormFirstAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        try
        {
            await context.HttpContext.Request.ReadFormAsync();
        }
        catch (Exception ex) when (ex is not BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
        {
            // A request that is no form, or whose form is damaged. MVC reads it again, meets the same error and
            // answers it.
        }

        await next();
    }
}
