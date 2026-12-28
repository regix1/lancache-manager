// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Options;


namespace LancacheManager.Core.Services;

/// <summary>
/// Manages Steam daemon Docker containers.
/// Inherits all shared daemon logic from PrefillDaemonServiceBase and provides
/// Steam-specific configuration (image names, SignalR event names, ban checking).
/// </summary>
public partial class SteamDaemonService : PrefillDaemonServiceBase
{
    private const string SteamDockerImage = "ghcr.io/regix1/steam-prefill-daemon:latest";
    private readonly SteamAuthStorageService? _authStorage;

    public SteamDaemonService(
        ILogger<SteamDaemonService> logger,
        ISignalRNotificationService notifications,
        IConfiguration configuration,
        IPathResolver pathResolver,
        IStateService stateService,
        PrefillSessionService sessionService,
        PrefillCacheService cacheService,
        IOptionsMonitor<PrefillNetworkOptions> networkOptions,
        ILancacheServerLocator locator,
        IPrefillContainerGatewayFactory containerGatewayFactory,
        IActivityRegistry? activityRegistry = null,
        IUnifiedOperationTracker? operationTracker = null,
        SteamAuthStorageService? authStorage = null,
        TimeProvider? cacheStatusClock = null,
        IServiceProvider? services = null)
        : base(logger, notifications, configuration, pathResolver, stateService, sessionService, cacheService, networkOptions, locator, containerGatewayFactory, activityRegistry, operationTracker, cacheStatusClock, services)
    {
        _authStorage = authStorage;
    }

    // === Abstract property implementations ===

    protected override string ServiceName => "Steam";
    protected override PrefillPlatform Platform => PrefillPlatform.Steam;
    protected override string ContainerPrefix => "steam-daemon-";
    protected override string DefaultDockerImage => SteamDockerImage;
    protected override string GetImageName()
        => _configuration["Prefill:SteamDockerImage"] ?? SteamDockerImage;
    protected override int GetGuestPermissionDurationHours()
        => _stateService.GetGuestPrefillDurationHours();


    public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
    {
        if (accountId is null && caller?.AuthenticationEnabled != false)
        {
            return new(false, null, "account-required");
        }

        if (_authStorage is null) return new(false, null, "not-supported");
        caller ??= new IntegrationCaller(accountId, Guid.Empty, true);
        var reason = _authStorage.GetIntegrationLoginReason(caller);
        if (reason is not null) return new(false, null, reason);
        var auth = _authStorage.GetIntegrationLogin(caller);
        if (auth is null || !string.Equals(auth.Mode, "authenticated", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, null, "no-saved-login");
        }

        if (string.IsNullOrWhiteSpace(auth.Username) || string.IsNullOrWhiteSpace(auth.RefreshToken))
        {
            return new(false, null, "no-saved-login");
        }

        return new(true, auth.Username, null);
    }

    protected override async Task<bool> ReuseIntegrationLoginAsync(
        DaemonSession session,
        Guid? accountId,
        Action onCommandDispatched,
        CancellationToken cancellationToken,
        IntegrationLease? lease = null)
    {
        if (_authStorage is null || lease is null) IntegrationLease.Refuse("attempt-required");
        _authStorage!.ValidateIntegrationLease(lease!);
        if (lease!.Caller?.AccountId != accountId) IntegrationLease.Refuse("owned-by-another-account");
        var auth = _authStorage.GetIntegrationLogin(lease);
        if (auth is null
            || !string.Equals(auth.Mode, "authenticated", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(auth.Username)
            || string.IsNullOrWhiteSpace(auth.RefreshToken))
        {
            return false;
        }

        if (await _sessionService.IsUsernameBannedAsync(auth.Username))
        {
            throw new ForbiddenException("This Steam account has been banned from using prefill.")
            {
                StageKey = "errors.prefill.banned"
            };
        }

        EnsureCurrentSession(session);
        _authStorage.ValidateIntegrationLease(lease);
        return await session.Client.ProvideAutoLoginWithDispatchAsync(
            session.Id,
            auth.Username,
            auth.RefreshToken,
            onCommandDispatched,
            cancellationToken);
    }

    public override Task<IntegrationLease> AcquireIntegrationLoginAsync(
        IntegrationCaller caller, CancellationToken cancellationToken = default)
    {
        if (_authStorage is null) IntegrationLease.Refuse("not-supported");
        return _authStorage!.AcquireIntegrationLoginAsync(caller, cancellationToken);
    }

    // === Diagnostics ===

    protected override string DiagnosticsConnectivityUrl => "https://api.steampowered.com/";
    protected override string[] DiagnosticsDnsDomains => new[]
    {
        "lancache.steamcontent.com",
        "steam.cache.lancache.net"
    };

    // === SignalR event names ===

    protected override string EventSessionCreated => SignalREvents.DaemonSessionCreated;
    protected override string EventSessionUpdated => SignalREvents.DaemonSessionUpdated;
    protected override string EventSessionTerminated => SignalREvents.DaemonSessionTerminated;
    protected override string EventAuthStateChanged => SignalREvents.AuthStateChanged;
    protected override string EventCredentialChallenge => SignalREvents.CredentialChallenge;
    protected override string EventStatusChanged => SignalREvents.StatusChanged;
    protected override string EventPrefillStateChanged => SignalREvents.PrefillStateChanged;
    protected override string EventPrefillProgress => SignalREvents.PrefillProgress;
    protected override string EventPrefillHistoryUpdated => SignalREvents.PrefillHistoryUpdated;
    protected override string EventSessionEnded => SignalREvents.SessionEnded;

    /// <summary>
    /// A name that is banned after it was typed has passed the check in <see cref="ProvideCredentialAsync"/>, so the
    /// finished sign-in asks again.
    /// </summary>
    protected override Task OnAuthenticatedAsync() => KickBannedSessionsAsync();

    // === Steam-specific credential handling (ban checking) ===

    /// <summary>
    /// Provides an encrypted credential in response to a challenge.
    /// Adds Steam-specific ban checking before delegating to the base implementation.
    /// </summary>
    public override async Task ProvideCredentialAsync(
        string sessionId,
        CredentialChallenge challenge,
        string credential,
        CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new KeyNotFoundException($"Session not found: {sessionId}");
        }

        // If this is the username credential, check for bans before proceeding
        if (challenge.CredentialType.Equals("username", StringComparison.OrdinalIgnoreCase))
        {
            // Check if this user is banned
            if (await _sessionService.IsUsernameBannedAsync(credential))
            {
                _logger.LogWarning("Blocked banned Steam user from logging in. Session: {SessionId}",
                    sessionId);

                // Clean up the pending challenge so the next login attempt starts fresh
                session.Client.ClearPendingChallenges();

                // Record the banned refusal before pushing the auth-state change so the run ending and
                // the pushed update both carry errors.prefill.banned instead of expiring as canceled. A cancel already
                // out owns its Canceled ending.
                lock (session.PrefillLock)
                {
                    session.AuthState = DaemonAuthState.NotAuthenticated;
                    if (!session.LoginCanceling)
                    {
                        session.LastLoginFailure = RunWarning.FromKey("errors.prefill.banned");
                        session.LastLoginFailureMessage = "This Steam account has been banned from using prefill.";
                    }
                }
                await NotifyAuthStateChangeAsync(session);

                throw new ForbiddenException("This Steam account has been banned from using prefill.")
                {
                    StageKey = "errors.prefill.banned"
                };
            }
        }

        // Delegate to base implementation for the actual credential exchange
        await base.ProvideCredentialAsync(sessionId, challenge, credential, cancellationToken);
    }
}
