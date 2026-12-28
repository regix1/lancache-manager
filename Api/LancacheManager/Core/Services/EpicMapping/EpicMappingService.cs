// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Core.Services.EpicMapping;

/// <summary>
/// Unified Epic Games mapping service for game discovery and download resolution.
/// Extends ConfigurableScheduledService for runtime-adjustable periodic catalog refresh.
/// </summary>
public partial class EpicMappingService : ConfigurableScheduledService, IDisposable, ISessionLoginCanceler
{
    private readonly EpicApiDirectClient _epicApiClient;
    private readonly EpicAuthStorageService _authStorage;
    private readonly ISignalRNotificationService _notifications;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStateService _stateService;
    private readonly TaskCompletionSource<bool> _startupAutoReconnectCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EpicPrefillDaemonService? _epicDaemonService;
    private Guid? _currentOperationId;

    // Auth state
    private bool _isAuthenticated;
    // A login is saved, but the last try to renew it ended without Epic refusing it.
    private bool _loginUnchecked;
    private string? _displayName;
    private DateTime? _lastCollectionUtc;
    private int _gamesDiscovered;
    private EpicOAuthTokens? _currentTokens;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    // Scheduling state
    private DateTime _lastRefreshTime = DateTime.MinValue;
    private Task? _currentRefreshTask;
    private CancellationTokenSource? _currentRefreshCts;
    private MappingOperationReporter? _currentMappingReporter;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private int _isRunning;
    private bool _disposed;

    // Progress tracking
    private EpicMappingStatus _currentStatus = EpicMappingStatus.Idle;
    private int _isProcessingInt;
    private double _currentProgressPercent;
    private int _lastNewGames;
    private int _lastUpdatedGames;

    // Public properties
    public bool IsAuthenticated => _isAuthenticated;
    public string? DisplayName => _displayName;
    public DateTime? LastCollectionUtc => _lastCollectionUtc;
    public int GamesDiscovered => _gamesDiscovered;

    protected override string ServiceName => "EpicMappingService";
    protected override TimeSpan StartupDelay => TimeSpan.Zero; // We handle our own initialization in InitializeAsync

    public EpicMappingService(
        ILogger<EpicMappingService> logger,
        EpicApiDirectClient epicApiClient,
        EpicAuthStorageService authStorage,
        ISignalRNotificationService notifications,
        IDbContextFactory<AppDbContext> dbContextFactory,
        IUnifiedOperationTracker operationTracker,
        IServiceScopeFactory scopeFactory,
        IStateService stateService)
        : base(logger, TimeSpan.FromHours(12)) // Default: 12 hour refresh interval
    {
        _epicApiClient = epicApiClient;
        _authStorage = authStorage;
        _notifications = notifications;
        _dbContextFactory = dbContextFactory;
        _operationTracker = operationTracker;
        _scopeFactory = scopeFactory;
        _stateService = stateService;
        _authStorage.ActiveLoginRemoved += ClearSession;
        _authStorage.ActiveLoginRemovalEnded += () =>
            PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.EpicAuthStatusChanged));
        _authStorage.PendingLoginDropped += CancelDroppedLogin;

        // Apply user-saved interval and run-on-startup overrides before the loop starts.
        LoadStateOverrides(stateService, ScheduleServiceKey);
    }

    protected override Task InitializeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("EpicMappingService starting...");
        Interlocked.Exchange(ref _isRunning, 1);

        // Load last refresh time from saved auth data (mirrors Steam loading from state.json)
        EpicAuthData? savedAuth = null;
        try
        {
            savedAuth = _authStorage.GetAuthData();
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or IOException)
        {
            // One login that cannot be read must not stop the whole app: only Epic is unavailable until it can.
            _logger.LogWarning(ex, "The saved Epic login could not be read; starting without the Epic reconnect");
        }
        var hasSavedCredentials = _authStorage.HasSavedCredentials();

        if (hasSavedCredentials)
        {
            _logger.LogInformation("Epic auth is configured - saved credentials found. Auto-reconnect will be attempted");
        }
        else
        {
            _logger.LogInformation("Epic auth is not configured - no saved credentials found. Epic game mapping will be unavailable until authentication is completed");
        }

        if (savedAuth?.LastAuthenticated is { } lastAuthenticated)
        {
            _lastRefreshTime = lastAuthenticated;
        }

        // Try auto-reconnect if we have saved credentials (auth only, no scanning)
        if (hasSavedCredentials)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), _cancellationTokenSource.Token);
                    await TryAutoReconnectAsync(_cancellationTokenSource.Token);
                }
                finally
                {
                    _startupAutoReconnectCompleted.TrySetResult(true);
                }
            }, _cancellationTokenSource.Token);
        }
        else
        {
            _startupAutoReconnectCompleted.TrySetResult(true);
        }

        // Subscribe to Epic prefill daemon auth state change events
        SubscribeDaemonEvents();

        return Task.CompletedTask;
    }

    protected override async Task CleanupAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("EpicMappingService stopping...");
        Volatile.Write(ref _isRunning, 0);

        // Unsubscribe from Epic daemon events before cleanup
        UnsubscribeDaemonEvents();

        if (!_cancellationTokenSource.IsCancellationRequested)
        {
            _cancellationTokenSource.Cancel();
        }

        _startupAutoReconnectCompleted.TrySetResult(true);

        // A login renewal that was sent keeps its answer before the app is gone; the session lock is free once it ended.
        try
        {
            if (await _sessionLock.WaitAsync(_authStorage.RenewalStopLimit, cancellationToken)) _sessionLock.Release();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host's time for the stop is used up.
        }
    }

    /// <summary>
    /// Returns current auth and progress status for REST endpoints.
    /// </summary>
    public EpicMappingAuthStatus GetAuthStatus(IntegrationCaller? caller = null, Guid? attemptId = null)
    {
        var access = caller is null ? null : GetIntegrationAccess(caller);
        // A saved sign-in maps its games before it ends, and a start is refused until then.
        if (_processingLogin is not null) access = access?.WhileLoginRuns();
        // Read before the account flag: a completed ending is recorded after the account is marked signed in, so a read
        // that finds it also finds the account signed in, unless a sign-out came after.
        var loginEnding = caller is null || attemptId is null ? null : _authStorage.GetIntegrationLoginEnding(caller, attemptId.Value);
        return new EpicMappingAuthStatus
        {
            IsAuthenticated = _isAuthenticated,
            LoginUnchecked = _loginUnchecked,
            CanManage = access?.CanManage ?? false,
            CanSignIn = access?.CanSignIn ?? false,
            CanLogout = access?.CanLogout ?? false,
            CanCancel = access?.CanCancel ?? false,
            CanRecover = access?.CanRecover ?? false,
            OwnershipReason = access?.OwnershipReason,
            AttemptId = access?.AttemptId,
            LoginExpiresAtUtc = access?.LoginExpiresAtUtc,
            LoginEnding = loginEnding,
            DisplayName = caller is null || access!.CanManage ? _displayName : null,
            LastCollectionUtc = _lastCollectionUtc,
            GamesDiscovered = _gamesDiscovered
        };
    }

    /// <summary>
    /// Returns schedule status for the REST endpoint.
    /// </summary>
    public EpicScheduleStatus GetScheduleStatus()
    {
        var refreshInterval = ConfiguredInterval;
        var timeSinceLastRefresh = DateTime.UtcNow - _lastRefreshTime;
        var nextRefreshIn = refreshInterval.TotalHours > 0 && _lastRefreshTime != DateTime.MinValue
            ? Math.Max(0, (refreshInterval - timeSinceLastRefresh).TotalSeconds)
            : 0;

        return new EpicScheduleStatus
        {
            RefreshIntervalHours = refreshInterval.TotalHours,
            IsProcessing = _isProcessingInt != 0,
            LastRefreshTime = _lastRefreshTime == DateTime.MinValue ? null : _lastRefreshTime,
            NextRefreshIn = nextRefreshIn,
            IsAuthenticated = _isAuthenticated,
            OperationId = _currentOperationId,
            Status = _currentStatus,
            ProgressPercent = _isProcessingInt != 0 ? _currentProgressPercent : 0
        };
    }

    public new void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Volatile.Write(ref _isRunning, 0);

        // Unsubscribe from Epic daemon events
        UnsubscribeDaemonEvents();

        try
        {
            if (!_cancellationTokenSource.IsCancellationRequested)
            {
                _cancellationTokenSource.Cancel();
            }
        }
        finally
        {
            _cancellationTokenSource.Dispose();
        }

        base.Dispose();
    }

    /// <summary>
    /// Subscribes to OnDaemonAuthenticated and OnAllDaemonsLoggedOut events
    /// from EpicPrefillDaemonService so we know when daemon auth state changes.
    /// </summary>
    private void SubscribeDaemonEvents()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            _epicDaemonService = scope.ServiceProvider.GetService<EpicPrefillDaemonService>();
            if (_epicDaemonService != null)
            {
                _epicDaemonService.OnDaemonAuthenticated += HandleDaemonAuthenticated;
                _epicDaemonService.OnAllDaemonsLoggedOut += HandleAllDaemonsLoggedOut;
                _logger.LogInformation("Subscribed to Epic daemon auth state change events");
            }
            else
            {
                _logger.LogDebug("EpicPrefillDaemonService not available - daemon event subscriptions skipped");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to subscribe to Epic daemon events");
        }
    }

    private void UnsubscribeDaemonEvents()
    {
        if (_epicDaemonService != null)
        {
            _epicDaemonService.OnDaemonAuthenticated -= HandleDaemonAuthenticated;
            _epicDaemonService.OnAllDaemonsLoggedOut -= HandleAllDaemonsLoggedOut;
            _epicDaemonService = null;
            _logger.LogDebug("Unsubscribed from Epic daemon auth state change events");
        }
    }

    private Task HandleDaemonAuthenticated()
    {
        _logger.LogInformation("Epic daemon authenticated - daemon session is now active");
        return Task.CompletedTask;
    }

    private Task HandleAllDaemonsLoggedOut()
    {
        _logger.LogInformation("All Epic daemons logged out - no daemons are active");
        return Task.CompletedTask;
    }
}
