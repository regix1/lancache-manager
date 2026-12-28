// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;

namespace LancacheManager.Security;

public sealed class GitHubEvents : OAuthEvents
{
    internal const string Issuer = "https://github.com";
    private readonly AccessService _accessService;
    private readonly ExternalSignInService _signInService;
    private readonly IOptionsMonitorCache<OAuthOptions> _oauthOptions;
    private readonly TimeProvider _clock;
    private readonly ILogger<GitHubEvents> _logger;

    public GitHubEvents(
        AccessService accessService,
        ExternalSignInService signInService,
        IOptionsMonitorCache<OAuthOptions> oauthOptions,
        TimeProvider clock,
        ILogger<GitHubEvents> logger)
    {
        _accessService = accessService;
        _signInService = signInService;
        _oauthOptions = oauthOptions;
        _clock = clock;
        _logger = logger;
    }

    public override async Task CreatingTicket(OAuthCreatingTicketContext context)
    {
        if (context.Properties is not { } properties
            || !TryReadTransaction(properties, out var loginId, out var revision, out var setup, out _)
            || !string.Equals(loginId, "github", StringComparison.Ordinal)
            || _accessService.GetLoginSettings(loginId, setup) is not { Kind: LoginKind.GitHub } settings
            || settings.Revision != revision
            || !AccessService.TryReadScheme(context.Scheme.Name, out var schemeKind, out var schemeSetup)
            || schemeKind != LoginKind.GitHub
            || schemeSetup != setup
            || string.IsNullOrWhiteSpace(context.AccessToken))
        {
            context.Fail("GitHub transaction state is missing");
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("LancacheManager/1.10.7");
        using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            context.Fail("GitHub did not return a valid user");
            return;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(context.HttpContext.RequestAborted);
        JsonDocument user;
        try
        {
            user = await JsonDocument.ParseAsync(stream, cancellationToken: context.HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            context.Fail("GitHub returned an invalid user response");
            return;
        }
        using (user)
        {
            if (user.RootElement.ValueKind != JsonValueKind.Object
                || !user.RootElement.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt64(out var userId)
                || userId <= 0)
            {
                context.Fail("GitHub returned an invalid user response");
                return;
            }

            var subject = userId.ToString(CultureInfo.InvariantCulture);
            context.Identity?.AddClaim(new Claim(ClaimTypes.NameIdentifier, subject));
            if (user.RootElement.TryGetProperty("login", out var login)
                && login.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(login.GetString()))
            {
                context.Identity?.AddClaim(new Claim(ClaimTypes.Name, login.GetString()!));
            }
        }
    }

    public override async Task TicketReceived(TicketReceivedContext context)
    {
        var setup = false;
        var ownerOnly = false;
        if (context.Properties is not { } properties
            || !TryReadTransaction(properties, out var loginId, out var revision, out setup, out ownerOnly)
            || context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) is not { } subject
            || !_accessService.IdentityAllowed(loginId, revision, setup, ownerOnly, Issuer, subject))
        {
            OidcEvents.RedirectFailure(context, "identity", setup || ownerOnly);
            return;
        }

        using var setupLease = setup
            ? await ExternalSignInService.EnterSetupAsync(context.HttpContext.RequestAborted)
            : null;
        var settings = _accessService.GetLoginSettings(loginId, setup);
        if (settings is null || settings.Revision != revision || !_signInService.ShownKeyIsCurrent(properties))
        {
            OidcEvents.RedirectFailure(context, "expired", setup || ownerOnly);
            return;
        }

        var deferOwner = setup && _accessService.CanDeferOidcAccount(loginId, revision);
        // Only a setup that started with sign-in off may finish while sign-in is off: it is the one that
        // turns sign-in on. A deferred owner saves no account, so its setup is refused here.
        var setupStartedWithSignInOff = setup
            && properties.Items.TryGetValue("access_sign_in_off", out var signInOff)
            && string.Equals(signInOff, "true", StringComparison.Ordinal);
        if (deferOwner && !setupStartedWithSignInOff && !_accessService.IsAuthenticationEnabled())
        {
            OidcEvents.RedirectFailure(context, "unavailable", returnToSetup: true);
            return;
        }

        // Read before the new session exists, so a failed read leaves no session without a cookie. A
        // deferred owner has no database to read and replaces no session.
        UserSession? held;
        ExternalSignInResult? signIn;
        try
        {
            held = deferOwner ? null : await _signInService.ReadHeldSessionAsync(context.HttpContext);
            signIn = deferOwner
                ? null
                : await _signInService.TryCreateSessionAsync(
                    settings,
                    setup || AccessService.IsOwner(settings, Issuer, subject),
                    Issuer,
                    subject,
                    context.HttpContext,
                    setupStartedWithSignInOff,
                    setup,
                    ExternalSignInService.ShownKeyHash(properties));
        }
        catch (ValidationException ex)
        {
            // The login's settings changed while this sign-in made its account, or no account name was free. The
            // handler's own error handling has already run, so the refusal is answered here as an expired sign-in.
            _logger.LogWarning(ex, "GitHub sign-in was refused while its account was made");
            OidcEvents.RedirectFailure(context, "expired", setup || ownerOnly);
            return;
        }
        catch (Exception ex)
        {
            // This runs after the authentication handler's own error handling, so a database that cannot be
            // reached would otherwise end on the raw error page. Nothing in the stack tells an unreachable
            // server from another provider fault, as the session handler notes.
            _logger.LogWarning(ex, "GitHub sign-in could not reach the database");
            OidcEvents.RedirectFailure(context, "unavailable", setup || ownerOnly);
            return;
        }

        if (signIn is null && !deferOwner)
        {
            OidcEvents.RedirectFailure(context, "unavailable", setup || ownerOnly);
            return;
        }

        if (setup)
        {
            bool promoted;
            try
            {
                promoted = await _signInService.CompleteSetupAsync(
                    signIn,
                    () => _signInService.ShownKeyIsCurrent(properties)
                        && _accessService.PromotePendingLogin(loginId, revision, Issuer, subject, signIn?.AccountId));
            }
            catch (ServiceUnavailableException ex)
            {
                _logger.LogWarning(ex, "GitHub settings could not be saved after verification");
                OidcEvents.RedirectFailure(context, "unavailable", returnToSetup: true);
                return;
            }
            if (!promoted)
            {
                OidcEvents.RedirectFailure(context, "expired", returnToSetup: true);
                return;
            }
            _oauthOptions.TryRemove(AccessService.GitHubScheme);
            _oauthOptions.TryRemove(AccessService.GitHubSetupScheme);
            await _signInService.RetireSharedSessionAsync(context.HttpContext);
            // A deferred owner's setup runs before the account database exists, so no session exists yet.
            if (signIn is not null)
            {
                try
                {
                    await _signInService.EndSessionsTheModeRefusesAsync(context.HttpContext, signIn);
                }
                catch (Exception ex) when (ex is not ValidationException)
                {
                    // The new session is already taken back out; the saved login stays, and the sessions its mode
                    // refuses are ended at the next start.
                    _logger.LogWarning(ex, "GitHub sign-in could not end the sessions the saved sign-in mode refuses");
                    OidcEvents.RedirectFailure(context, "unavailable", returnToSetup: true);
                    return;
                }
            }
        }

        var setupSavedLocation = $"/?accessSetup=1&loginTest=success&loginId={Uri.EscapeDataString(loginId)}";
        if (signIn is not null)
        {
            try
            {
                await _signInService.EndGuestSessionAsync(held, context.HttpContext, signIn);
                await _signInService.EndReplacedSessionAsync(held, context.HttpContext, signIn);
            }
            catch (Exception ex) when (ex is not ValidationException)
            {
                // The new session is already taken back out and its cookie is not set, so the browser keeps the
                // session it held; this runs after the handler's own error handling, so the failure is answered here
                // as the one at the session's creation is. A setup's login is already saved, so the setup answers
                // saved while the browser keeps the session it held.
                _logger.LogWarning(ex, "GitHub sign-in could not end the session this browser held");
                if (setup)
                {
                    context.HandleResponse();
                    context.Response.Redirect(setupSavedLocation);
                    return;
                }
                OidcEvents.RedirectFailure(context, "unavailable", ownerOnly);
                return;
            }
            _signInService.SetSessionCookie(context.HttpContext, signIn);
        }

        context.HandleResponse();
        context.Response.Redirect(setup
            ? setupSavedLocation
            : ownerOnly ? "/?accessSetup=1" : "/");
    }

    public override Task RemoteFailure(RemoteFailureContext context)
    {
        _logger.LogWarning(context.Failure, "GitHub sign-in failed");
        context.HandleResponse();
        var returnToSetup = context.Properties is { } properties
            && TryReadTransaction(properties, out _, out _, out var setup, out var ownerOnly)
            && (setup || ownerOnly);
        var code = OidcEvents.FailureCode(
            context.Failure,
            context.Properties,
            context.Options.RemoteAuthenticationTimeout,
            _clock.GetUtcNow());
        context.Response.Redirect(OidcEvents.FailureLocation(code, returnToSetup));
        return Task.CompletedTask;
    }

    private static bool TryReadTransaction(
        AuthenticationProperties properties,
        out string loginId,
        out long revision,
        out bool setup,
        out bool ownerOnly)
    {
        loginId = properties.Items.TryGetValue("login_id", out var id) ? id ?? string.Empty : string.Empty;
        revision = 0;
        setup = properties.Items.TryGetValue("access_setup", out var setupValue)
            && string.Equals(setupValue, "true", StringComparison.Ordinal);
        ownerOnly = properties.Items.TryGetValue("access_owner", out var ownerValue)
            && string.Equals(ownerValue, "true", StringComparison.Ordinal);
        return properties.Items.TryGetValue("access_revision", out var revisionValue)
            && long.TryParse(revisionValue, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
    }

}
