// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services;

namespace LancacheManager.Security;

/// <summary>
/// Keeps a banned guest banned after a new guest start in the same browser. Each start makes a new
/// session, and a guest has no account, so a cookie of its own remembers the browser's last guest
/// sessions. It outlives the session cookie, and signing out leaves it in place. A guest who clears the
/// browser's data comes back as somebody new.
/// </summary>
public sealed class GuestBanCookie
{
    private const string CookieName = "LancacheManager.GuestSessions";
    private const string Purpose = "guest-ban";

    // An admin can ban a guest by an older prefill in the list, whose session the guest has left since.
    private const int KeptSessions = 10;

    private readonly ProtectedSessionIds _sessionIds;
    private readonly PrefillSessionService _prefillSessions;
    private readonly IConfiguration _configuration;

    public GuestBanCookie(
        ProtectedSessionIds sessionIds,
        PrefillSessionService prefillSessions,
        IConfiguration configuration)
    {
        _sessionIds = sessionIds;
        _prefillSessions = prefillSessions;
        _configuration = configuration;
    }

    /// <summary>
    /// The guest sessions this browser had. A ban on any of them is a ban of the guest who uses it now.
    /// </summary>
    public Guid[] Read(HttpContext httpContext) =>
        _sessionIds.Read(Purpose, httpContext.Request.Cookies[CookieName]);

    /// <summary>
    /// Adds the browser's new guest session to the ones it had. A ban stays on the session it was stored for,
    /// so it holds also when this answer never reaches the browser.
    /// </summary>
    /// <param name="heldGuestSessionId">The guest session the browser held until now. A version without this cookie made it when the cookie does not name it.</param>
    public async Task RememberAsync(HttpContext httpContext, Guid sessionId, Guid? heldGuestSessionId)
    {
        Guid[] earlier = Read(httpContext);
        if (heldGuestSessionId is { } held && !earlier.Contains(held))
            earlier = [held, .. earlier];

        // A banned session is never the one that is dropped, however often the guest starts again.
        List<Guid> banned = await _prefillSessions.GetBannedIdsAsync(earlier);

        httpContext.Response.Cookies.Append(
            CookieName,
            _sessionIds.Protect(Purpose,
                [sessionId, .. banned, .. earlier.Except(banned).Take(KeptSessions - 1 - banned.Count)]),
            new CookieOptions
            {
                HttpOnly = true,
                // Same rule as the session cookie (SessionService.SetSessionCookie).
                Secure = _configuration.GetValue<bool>("Security:ForceSecureCookies") || httpContext.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                MaxAge = TimeSpan.FromDays(365)
            });
    }
}
