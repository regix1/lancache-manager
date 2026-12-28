// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Models;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace LancacheManager.Core.Services;

/// <summary>
/// Manages Xbox / Microsoft Store Prefill daemon Docker containers.
/// Inherits all shared container management from PrefillDaemonServiceBase.
///
/// Xbox prefill is login-required: the user authenticates with Microsoft via the OAuth
/// device-code flow in their OWN browser, so no password/cookie ever enters the container.
/// Because it is login-required, the session starts <see cref="DaemonAuthState.NotAuthenticated"/>
/// (the base default - NOT overridden), and bans must be enforced after authentication when the
/// gamertag/display name is known (mirrors Epic). The daemon's status DisplayName populates
/// session.Username via the generalized capture in PrefillDaemonServiceBase.Notifications.cs.
/// </summary>
public class XboxPrefillDaemonService : PrefillDaemonServiceBase
{
    private const string XboxDockerImage = "ghcr.io/regix1/xbox-prefill-daemon:latest";

    private readonly XboxMappingService _mappingService;
    private readonly XboxAuthStorageService? _authStorage;

    public XboxPrefillDaemonService(
        ILogger<XboxPrefillDaemonService> logger,
        ISignalRNotificationService notifications,
        IConfiguration configuration,
        IPathResolver pathResolver,
        IStateService stateService,
        PrefillSessionService sessionService,
        PrefillCacheService cacheService,
        XboxMappingService mappingService,
        IOptionsMonitor<PrefillNetworkOptions> networkOptions,
        ILancacheServerLocator locator,
        IPrefillContainerGatewayFactory containerGatewayFactory,
        IActivityRegistry? activityRegistry = null,
        IUnifiedOperationTracker? operationTracker = null,
        XboxAuthStorageService? authStorage = null,
        TimeProvider? cacheStatusClock = null,
        IServiceProvider? services = null)
        : base(logger, notifications, configuration, pathResolver, stateService, sessionService, cacheService, networkOptions, locator, containerGatewayFactory, activityRegistry, operationTracker, cacheStatusClock, services)
    {
        _mappingService = mappingService;
        _authStorage = authStorage;
    }

    // Route per-connection and broadcast notifications to the Xbox prefill hub
    protected override string HubRoutingTarget => "xbox";

    // Service identity
    protected override string ServiceName => "Xbox";
    protected override PrefillPlatform Platform => PrefillPlatform.Xbox;
    protected override string ContainerPrefix => "xbox-daemon-";
    protected override string DefaultDockerImage => XboxDockerImage;

    // Xbox is login-required - it inherits InitialAuthState = NotAuthenticated (do NOT override
    // to Authenticated; that is only for anonymous services like Battle.net/Riot).

    protected override string GetImageName()
        => _configuration["Prefill:XboxDockerImage"] ?? XboxDockerImage;
    protected override int GetGuestPermissionDurationHours()
        => _stateService.GetXboxGuestPrefillDurationHours();

    public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
    {
        if (accountId is null && caller?.AuthenticationEnabled != false)
        {
            return new IntegrationLoginAvailability(false, null, "account-required");
        }

        if (_authStorage is null) return new IntegrationLoginAvailability(false, null, "not-supported");
        caller ??= new IntegrationCaller(accountId, Guid.Empty, true);
        var reason = _authStorage.GetIntegrationLoginReason(caller);
        if (reason is not null) return new IntegrationLoginAvailability(false, null, reason);
        var auth = _authStorage.GetIntegrationLogin(caller);
        return string.IsNullOrWhiteSpace(auth?.RefreshToken)
            ? new IntegrationLoginAvailability(false, null, "no-saved-login")
            : new IntegrationLoginAvailability(true, auth.DisplayName, null);
    }

    public override Task<IntegrationLease> AcquireIntegrationLoginAsync(IntegrationCaller caller, CancellationToken cancellationToken)
    {
        if (_authStorage is null) IntegrationLease.Refuse("not-supported");
        return _authStorage!.AcquireIntegrationLoginAsync(caller, cancellationToken);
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
        if (string.IsNullOrWhiteSpace(auth.RefreshToken)) return false;
        EnsureCurrentSession(session);
        lease.Validate();
        return await session.Client.ProvideXboxAutoLoginWithDispatchAsync(
            session.Id, auth.RefreshToken, onCommandDispatched, cancellationToken);
    }

    // Diagnostics
    protected override string DiagnosticsConnectivityUrl => "https://displaycatalog.mp.microsoft.com/";
    protected override string[] DiagnosticsDnsDomains => new[]
    {
        "assets1.xboxlive.com",
        "dl.delivery.mp.microsoft.com"
    };

    // SignalR event names (Xbox-specific)
    protected override string EventSessionCreated => SignalREvents.XboxDaemonSessionCreated;
    protected override string EventSessionUpdated => SignalREvents.XboxDaemonSessionUpdated;
    protected override string EventSessionTerminated => SignalREvents.XboxDaemonSessionTerminated;
    protected override string EventAuthStateChanged => SignalREvents.XboxAuthStateChanged;
    protected override string EventCredentialChallenge => SignalREvents.XboxCredentialChallenge;
    protected override string EventStatusChanged => SignalREvents.XboxStatusChanged;
    protected override string EventPrefillStateChanged => SignalREvents.XboxPrefillStateChanged;
    protected override string EventPrefillProgress => SignalREvents.XboxPrefillProgress;
    protected override string EventPrefillHistoryUpdated => SignalREvents.XboxPrefillHistoryUpdated;
    protected override string EventSessionEnded => SignalREvents.XboxSessionEnded;

    // Xbox daemon uses a distinct HKDF info string for the socket handshake encryption context
    protected override string CredentialEncryptionHkdfInfo => "XboxPrefill-Credential-Encryption";

    /// <summary>
    /// After authentication, check for banned Xbox users. Mirrors Epic: Xbox uses device-code auth
    /// (no credential paste), so the username ban cannot be checked at credential time - it must be
    /// enforced once the daemon reports the authenticated gamertag/display name.
    ///
    /// NOTE: catalog mapping is deliberately NOT driven from here. Mapping is owned by the scheduled
    /// <see cref="LancacheManager.Core.Services.Xbox.XboxCatalogMappingService"/> (a schedule + manual trigger
    /// + an on-authentication nudge it wires via <c>OnDaemonAuthenticated</c>), so prefill is no longer
    /// the mapping mechanic - a game downloaded on a real Xbox/PC gets named without any prefill.
    /// </summary>
    protected override Task OnAuthenticatedAsync()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await KickBannedSessionsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enforce Xbox username bans after authentication");
            }
        });

        return Task.CompletedTask;
    }

    protected override Task OnRunDownloadedAsync() => _mappingService.ResolveDownloadsAsync();

    /// <summary>
    /// Collects the Xbox catalog from every authenticated session via the daemon's <c>get-cdn-info</c>
    /// command and persists it (product-&gt;title mappings + per-file CDN URL fragments) via
    /// <see cref="XboxMappingService.MergeDaemonCatalogAsync"/>, so the resolver can map opaque
    /// <c>wsus</c>/<c>xboxlive</c> cache hits back to Xbox titles. This is the PRODUCER side of the Xbox
    /// naming feature - without it the XboxCdnPatterns/XboxGameMappings tables stay empty and downloads
    /// never auto-name. It is DRIVEN BY <see cref="LancacheManager.Core.Services.Xbox.XboxCatalogMappingService"/>
    /// (a schedule + manual trigger + an on-authentication nudge), NOT by a user prefill, so a game
    /// downloaded on a real Xbox/PC is named on the next pass (get-cdn-info returns the FULL owned catalog,
    /// not just prefilled titles). The method lives here because it needs the protected session set.
    /// Best-effort: a failure here never affects the prefill session. Returns the total number of CDN
    /// patterns newly persisted across all authenticated sessions as <see cref="WorkCount.Done"/>, and
    /// how many sessions failed to give their whole catalog as <see cref="WorkCount.Failed"/>.
    /// </summary>
    public async Task<WorkCount> RefreshCatalogFromActiveSessionsAsync(CancellationToken cancellationToken = default)
    {
        var totalNewPatterns = 0;
        var failedSessions = 0;

        foreach (var session in _sessions.Values)
        {
            if (session.AuthState != DaemonAuthState.Authenticated) continue;

            try
            {
                _logger.LogInformation(
                    "Collecting Xbox CDN patterns from session {SessionId}",
                    session.Id);

                CdnInfoResult catalog = await session.Client.GetCdnInfoAsync(cancellationToken);
                if (catalog.Apps.Count == 0)
                {
                    _logger.LogInformation("No Xbox CDN info returned from session {SessionId}", session.Id);
                }
                else
                {
                    int newPatterns = await _mappingService.MergeDaemonCatalogAsync(catalog.Apps, cancellationToken);
                    totalNewPatterns += newPatterns;
                    _logger.LogInformation(
                        "Xbox catalog collected from session {SessionId}: {Apps} apps, {NewPatterns} new CDN patterns",
                        session.Id, catalog.Apps.Count, newPatterns);
                }

                // After the merge, so a session whose merge throws counts once.
                if (catalog.FailedApps > 0)
                {
                    failedSessions++;
                    _logger.LogWarning(
                        "Xbox session {SessionId} could not read {FailedApps} game(s) of its catalog",
                        session.Id, catalog.FailedApps);
                }
            }
            // A cancel of the catalog run ends the run; it is no session's failure.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failedSessions++;
                _logger.LogWarning(ex,
                    "Failed to collect Xbox CDN patterns from session {SessionId} (daemon may not support get-cdn-info yet)",
                    session.Id);
            }
        }

        return new WorkCount(totalNewPatterns, failedSessions);
    }

    /// <summary>
    /// Override cache status check for Xbox since it uses string app IDs (Microsoft Store ProductIds),
    /// not uint depot/manifest pairs. Sends app IDs directly to the Xbox daemon which checks prefilled
    /// versions against the latest available for each product.
    /// </summary>
    public override Task<CacheStatusResult> GetCacheStatusAsync(
        string sessionId,
        List<string> appIds,
        DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
        => GetStringAppCacheStatusAsync(sessionId, appIds, expiresAtUtc, cancellationToken);
}
