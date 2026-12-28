// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using SteamKit2;


namespace LancacheManager.Core.Services.SteamKit2;

/// <summary>
/// SteamKit2 service for real-time Steam depot mapping using PICS.
/// Extends ConfigurableScheduledService for runtime-adjustable periodic PICS crawls.
/// </summary>
public partial class SteamKit2Service : ConfigurableScheduledService, IDisposable, ISessionLoginCanceler
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SteamService _steamService;
    private readonly StateService _stateService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISignalRNotificationService _notifications;
    private readonly SteamWebApiService _steamWebApiService;
    private readonly SteamAuthStorageService _steamAuthRepository;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly PrefillCacheService _prefillCache;
    private readonly uint _steamLoginId;
    private SteamClient? _steamClient;
    private CallbackManager? _manager;
    private SteamUser? _steamUser;
    private SteamApps? _steamApps;

    private bool _isRunning = false;
    // Volatile: written on the SteamKit2 callback thread, read as load-bearing fast-fail
    // checks on the crawl thread (WaitForCallbackAsync/WaitForProductInfoAsync).
    private volatile bool _isLoggedOn = false;
    private volatile bool _sessionReplaced;
    private (Guid? Owner, string Token)? _sessionCredential;
    private long _sessionAuthVersion;
    private volatile bool _intentionalDisconnect = false;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private Task? _currentBuildTask;
    private CancellationTokenSource? _currentRebuildCts;
    private MappingOperationReporter? _currentMappingReporter;
    private Guid? _currentPicsOperationId;
    private readonly ConcurrentDictionary<Guid, string> _depotRunFailures = new();
    private DepotScanMode _activeDepotScanMode;
    private int _rebuildActive;
    // Taken with _rebuildActive and released with it at the end of the run's own code, so every conflict check
    // sees the run until then, also after a force stop has ended its card.
    private IDisposable? _depotRunHold;

    // Set while a PICS crawl runs, the one rebuild holder that uses the Steam session.
    private volatile bool _picsCrawlRunning;

    // A sign-in now outlives the request that started it, so a second submit can arrive while the
    // first credentials poll is still waiting on a phone tap. Without this guard that second submit
    // would register a second depotMapping operation and the bar would show two sign-in cards.
    private int _loginActive;

    // The in-flight sign-in's tracked operation, so closing the login modal can stop its credentials
    // poll. Held apart from _currentMappingReporter because a PICS rebuild writes that field, and
    // canceling a sign-in must never stop a crawl. Volatile because the poll task clears it in its
    // finally while a request thread reads it.
    private volatile MappingOperationReporter? _loginReporter;
    private bool _disposed;
    private bool _initialized;

    // All Steam session transitions (connect/logon/credentials auth) are serialized through this
    // gate. The gate holder is the ONLY code that creates or awaits _connectedTcs/_loggedOnTcs;
    // the SteamKit2 callbacks only complete or fault them. Everything else calls EnsureSessionAsync.
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private long _sessionVersion;
    // Ends every session request that began before a sign-out, the ones that still wait for the gate included. A
    // sign-out replaces it under _loginOwnerLock, so a request that begins later is not touched.
    private CancellationTokenSource _signOut = new();
    // Attempts per session transition. Transient CM failures (TryAnotherCM / dropped auth jobs /
    // mid-handshake disconnects) rotate to a different CM server between attempts - SteamKit2
    // marks the failing endpoint bad, so staying on the same connection would just fail again.
    private const int MaxLogonAttempts = 3;
    // How long a connect, and then a logon, waits for Steam's answer.
    private readonly TimeSpan _sessionStepLimit = TimeSpan.FromSeconds(60);
    // Attempts per PICS batch when the connection drops mid-crawl; the session is re-established
    // between tries so the batch's data is retried instead of silently dropped.
    private const int MaxBatchConnectionRetries = 3;

    // Scheduling for periodic PICS crawls
    private DateTime _lastCrawlTime = DateTime.MinValue;
    // Placeholder until InitializeAsync loads the stored mode; matches the fresh-install default in
    // ManagerState so a tick that lands before initialization cannot start an unusable scan.
    private object _crawlIncrementalMode = "github"; // true (incremental) / false (full) / "github"
    // Held over the two writes of a changed mode, the stored one and the one in use, so two saves that
    // overlap cannot leave them apart. Taken before the state service's own lock.
    private readonly object _crawlModeLock = new();
    private readonly PicsDataService _picsDataService;
    private uint _lastChangeNumberSeen;
    private readonly object _baselineLock = new();
    private long _baselineVersion;
    private bool _baselineCommitted;
    private bool _lastScanWasForced = false; // Track if the last scan was forced to be full due to Steam requirements
    private bool _automaticScanSkipped = false; // Track if an automatic scan was skipped due to requiring full scan
    // The figures the viability check reported when it abandoned that scan. Only meaningful while
    // _automaticScanSkipped is true, which is the only condition under which PendingFullScan reads them.
    private uint _skippedScanChangeGap;
    private int _skippedScanEstimatedApps;

    // depotId -> set of appIds (can be multiple for shared depots)
    private readonly ConcurrentDictionary<uint, HashSet<uint>> _depotToAppMappings = new();
    // depotId -> owner appId (from depotfromapp PICS field)
    private readonly ConcurrentDictionary<uint, uint> _depotOwners = new();
    // appId -> lower-case PICS common.type value ("unknown" when no answer gave one)
    private readonly ConcurrentDictionary<uint, string> _appTypes = new();
    // depotId -> game listing state for depots that got their first owner in the current scan
    private readonly ConcurrentDictionary<uint, ScanDepotListing> _scanDepotListings = new();
    private readonly HashSet<uint> _scannedApps = new();
    // Every app this scan asked Steam about or had to leave unasked, without the ones Steam does not know.
    private readonly HashSet<uint> _askedApps = new();

    // Cache for app names
    private readonly ConcurrentDictionary<uint, string> _appNames = new();

    // Cache for depot names (from PICS depot "name" field)
    private readonly ConcurrentDictionary<uint, string> _depotNames = new();

    // Tune batch sizes to stay friendly
    private const int AppBatchSize = 200; // was 400 - Above 200, token/product calls time out more frequently
    // An answer with hashes only is small, and each batch waits for its slowest download, so few large batches are faster.
    private const int HashBatchSize = 800;

    // After about 40,000 apps in one anonymous session Steam keeps answering but leaves out the depots, so a long
    // scan logs on again well before that.
    private const int AppsPerSession = 25_000;
    private int _appsThisSession;
    private readonly HashSet<uint> _tokenRefusedApps = new();
    // The apps an earlier run could not read; that run has told about them.
    private HashSet<uint> _pendingBefore = [];
    // The undecided depots the depot file lists: those of an earlier run, and from the first save on this scan's own.
    private List<UndecidedDepot> _undecidedInFile = [];
    // The owners a full scan emptied from the map when it started, without the depots the file lists as undecided under
    // that owner. Only compared with; empty in an incremental scan.
    private Dictionary<uint, uint> _storedOwners = [];
    private readonly TimeSpan _textRetryPause = TimeSpan.FromSeconds(30);

    // Task completion sources for async operations
    private TaskCompletionSource? _connectedTcs;
    private TaskCompletionSource? _loggedOnTcs;

    // Progress tracking for PICS crawl
    private int _totalAppsToProcess;
    private int _processedApps;
    private int _totalBatches;
    private int _processedBatches;
    private DepotScanPhase _currentStatus = DepotScanPhase.Idle;
    private string? _lastErrorMessage = null;
    private int _sessionStartDepotCount = 0;  // Track depot count at start of session

    protected override string ServiceName => "SteamKit2Service";
    protected override TimeSpan StartupDelay => TimeSpan.Zero; // We handle our own initialization in InitializeAsync

    /// <summary>
    /// Check if we're truly using Steam authenticated mode (not just connected)
    /// </summary>
    public bool IsSteamAuthenticated
    {
        get
        {
            var authMode = _stateService.GetSteamAuthMode();
            var isAuthenticated = authMode == SteamAuthMode.Authenticated
                && !string.IsNullOrWhiteSpace(_stateService.GetSteamUsername())
                && !string.IsNullOrWhiteSpace(_stateService.GetSteamRefreshToken());
            return isAuthenticated;
        }
    }

    public IntegrationAccess GetIntegrationAccess(IntegrationCaller caller)
    {
        IntegrationAccess access = _steamAuthRepository.GetIntegrationAccess(caller);
        // True while a sign-in still runs after its pending record left the store (for example, while Steam answers a canceled request).
        return _loginReporter is null ? access : access.WhileLoginRuns();
    }

    public IntegrationLoginEnding? GetIntegrationLoginEnding(IntegrationCaller caller, Guid attemptId)
        => _steamAuthRepository.GetIntegrationLoginEnding(caller, attemptId);

    public async Task SetModeAsync(IntegrationCaller caller, SteamAuthMode mode)
    {
        await _steamAuthRepository.RunIntegrationActionAsync(caller, () =>
        {
            var auth = _steamAuthRepository.GetAuthData();
            if ((caller.AuthenticationEnabled && mode == SteamAuthMode.Anonymous && auth.OwnerAccountId is not null)
                || (mode == SteamAuthMode.Authenticated && !IsSteamAuthenticated))
                IntegrationLease.Refuse("integration-sign-in-required");
            _stateService.SetSteamAuthMode(mode);
        });
        await _notifications.NotifyAdminAsync(SignalREvents.SteamAuthStatusChanged);
    }

    public SteamKit2Service(
        ILogger<SteamKit2Service> logger,
        IServiceScopeFactory scopeFactory,
        SteamService steamService,
        PicsDataService picsDataService,
        StateService stateService,
        IHttpClientFactory httpClientFactory,
        ISignalRNotificationService notifications,
        SteamWebApiService steamWebApiService,
        SteamAuthStorageService steamAuthRepository,
        IUnifiedOperationTracker operationTracker,
        PrefillCacheService prefillCache)
        : base(logger, TimeSpan.FromHours(1)) // Default: 1 hour crawl interval
    {
        _scopeFactory = scopeFactory;
        _steamService = steamService;
        _picsDataService = picsDataService;
        _stateService = stateService;
        _httpClientFactory = httpClientFactory;
        _notifications = notifications;
        _steamWebApiService = steamWebApiService;
        _steamAuthRepository = steamAuthRepository;
        _operationTracker = operationTracker;
        _prefillCache = prefillCache;
        // The status is read from the store, so an account delete leaves nothing to clear here.
        _steamAuthRepository.ActiveLoginRemovalEnded += () =>
            PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.SteamAuthStatusChanged));
        _steamAuthRepository.PendingLoginDropped += CancelDroppedLogin;

        // Use range 16384-65535 to avoid collision with steam-prefill-daemon (0-16383)
        _steamLoginId = (uint)new Random().Next(16384, 65536);
        _logger.LogInformation("Generated unique Steam LoginID: {LoginID} (0x{LoginIDHex:X8})", _steamLoginId, _steamLoginId);

        // Apply user-saved schedule overrides
        LoadStateOverrides(stateService, ScheduleServiceKey);
    }

    /// <summary>
    /// Clears all Steam authentication data (PICS login + Web API key) and ends the on-demand prefill sessions
    /// Used during security operations like API key regeneration or session clearing
    /// </summary>
    public async Task ClearAllSteamAuthAsync()
    {
        try
        {
            await using IntegrationLease release = await _steamAuthRepository.BeginIntegrationReleaseAsync();
            // Capture API key status BEFORE clearing
            bool hadWebApiKey = !string.IsNullOrWhiteSpace(_steamAuthRepository.GetAuthData().SteamApiKey);

            // Only here, not in the sign-out: an on-demand prefill session signs in with an account of its own.
            using (IServiceScope scope = _scopeFactory.CreateScope())
            {
                SteamDaemonService? daemon = scope.ServiceProvider.GetService<SteamDaemonService>();
                if (daemon is not null)
                    await daemon.TerminateAllSessionsAsync("Steam PICS authentication logged out", includePersistent: false);
            }

            await LogoutAsync(release);
            _steamAuthRepository.ClearAuthData();
            _logger.LogInformation("Cleared Steam PICS auth data");

            if (hadWebApiKey)
            {
                _steamWebApiService.RemoveApiKey(accountId: null);
                _logger.LogInformation("Cleared Steam Web API key");
                // Not awaited: this method holds the Steam sign-in lock, and a slow window must not keep it.
                _notifications.NotifyAllFireAndForget(SignalREvents.SteamWebApiKeyChanged);
            }
        }
        finally
        {
            // The release has ended here, so a window that reads the status on this event may sign in again.
            await _notifications.NotifyAdminAsync(SignalREvents.SteamAuthStatusChanged);
        }
    }

    protected override async Task InitializeAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting SteamKit2Service with PICS depot mapping");

        // Load DB-dependent state - failures here must not crash the app
        try
        {
            // Load existing depot mappings from database first
            await LoadDepotMappingsAsync(cancellationToken: cancellationToken);

            // Initialize session tracking to current count (so session shows 0 when idle)
            _sessionStartDepotCount = _depotToAppMappings.Count;

            // Load saved crawl mode from state
            _crawlIncrementalMode = _stateService.GetCrawlIncrementalMode();
            var modeStr = CrawlModeLabel(_crawlIncrementalMode);
            _logger.LogInformation("Loaded crawl mode from state: {Mode}", modeStr);

            // Load PICS metadata (crawl time and change number) from JSON or state
            await LoadPicsMetadataAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SteamKit2Service failed to load state from database - will retry on next scheduled tick");
            _initialized = false;
            return;
        }

        // Initialize SteamKit2 - these are in-memory only and should not fail due to DB
        InitializeSteamClient();

        _isRunning = true;
        _initialized = true;

        // Start callback handling loop
        _ = Task.Run(() => HandleCallbacksAsync(_cancellationTokenSource.Token), _cancellationTokenSource.Token);

        if (ConfiguredInterval.TotalHours > 0)
        {
            _logger.LogInformation("Enabled automatic PICS crawls every {Hours} hour(s)", ConfiguredInterval.TotalHours);
        }
        else
        {
            _logger.LogInformation("Automatic PICS crawls are disabled (interval = 0)");
        }
    }

    protected override async Task CleanupAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping SteamKit2Service");

        _isRunning = false;

        if (!_cancellationTokenSource.IsCancellationRequested)
        {
            _cancellationTokenSource.Cancel();
        }

        _intentionalDisconnect = true;
        await DisconnectAsync();

        if (_currentBuildTask is not null)
        {
            try
            {
                await _currentBuildTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Steam depot crawl canceled during shutdown");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exception during Steam depot crawl shutdown - expected during cancellation");
            }
        }

        _logger.LogInformation("SteamKit2Service stopped");
    }

    private void InitializeSteamClient()
    {
        var client = new SteamClient();
        _steamClient = client;
        _manager = new CallbackManager(client);
        _steamUser = client.GetHandler<SteamUser>();
        _steamApps = client.GetHandler<SteamApps>();
        _sessionAuthVersion = _steamAuthRepository.IntegrationVersion;
        _manager.Subscribe<SteamClient.ConnectedCallback>(callback =>
        {
            lock (_loginOwnerLock)
                if (ReferenceEquals(client, _steamClient)) OnConnected(callback);
        });
        _manager.Subscribe<SteamClient.DisconnectedCallback>(callback =>
        {
            lock (_loginOwnerLock)
                if (ReferenceEquals(client, _steamClient)) OnDisconnected(callback);
        });
        _manager.Subscribe<SteamUser.LoggedOnCallback>(callback =>
        {
            lock (_loginOwnerLock)
                if (ReferenceEquals(client, _steamClient)) OnLoggedOn(callback);
        });
        _manager.Subscribe<SteamUser.LoggedOffCallback>(callback =>
        {
            lock (_loginOwnerLock)
                if (ReferenceEquals(client, _steamClient)) OnLoggedOff(callback);
        });
    }

    private async Task HandleCallbacksAsync(CancellationToken cancellationToken)
    {
        while (_isRunning && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                _manager?.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                await Task.Yield();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in callback handling");
                await Task.Delay(1000, cancellationToken);
            }
        }
    }

    public new void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isRunning = false;

        try
        {
            if (!_cancellationTokenSource.IsCancellationRequested)
            {
                _cancellationTokenSource.Cancel();
            }

            _steamClient?.Disconnect();
        }
        finally
        {
            _cancellationTokenSource.Dispose();
            lock (_loginOwnerLock)
            {
                _signOut.Dispose();
                _emailSignIn = null;
            }
        }

        base.Dispose();
    }

    // ===== Consolidated Helper Methods =====

    /// <summary>
    /// Clears stored Steam credentials and resets to anonymous mode.
    /// Explicit logout preserves private saved sign-ins; rejection removes only the used credential.
    /// </summary>
    private bool ClearSteamCredentials(bool invalidateSavedLogin = false)
    {
        lock (_loginOwnerLock)
        {
            var credential = _sessionCredential;
            // A new sign-in uses no saved login, so a refused one must not read a file that may be damaged.
            if (invalidateSavedLogin && credential is null) return false;
            var current = _steamAuthRepository.GetAuthData();
            if (invalidateSavedLogin && (!_steamAuthRepository.IsIntegrationCurrent(_sessionAuthVersion)
                || current.OwnerAccountId != credential!.Value.Owner
                || current.RefreshToken != credential.Value.Token))
            {
                return false;
            }
            var cleared = false;
            Action<SteamAuthData> update = auth =>
            {
                if (invalidateSavedLogin && (credential == null
                    || auth.OwnerAccountId != credential.Value.Owner
                    || auth.RefreshToken != credential.Value.Token))
                {
                    return;
                }

                // The owner's copy is this login or an older one. It goes first: without the login in force nothing names
                // its owner.
                if (invalidateSavedLogin && auth.OwnerAccountId is Guid owner) _steamAuthRepository.ClearSavedLogin(owner);
                auth.OwnerAccountId = null;
                auth.RefreshToken = null;
                auth.Username = null;
                auth.LastAuthenticated = null;
                auth.Mode = SteamAuthMode.Anonymous.ToWireString();
                cleared = true;
            };
            if (invalidateSavedLogin)
            {
                try
                {
                    if (_steamAuthRepository.TryUpdateAuth(_sessionAuthVersion, update) is null) return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The login files stay until a later refusal or sign-out can write the folder again, so still report
                    // the rejection and unblock any pending logon wait.
                    _logger.LogError(ex, "Steam refused the saved sign-in, but the login files could not be cleared");
                    return true;
                }
            }
            else _steamAuthRepository.UpdateAuthData(update);
            return cleared;
        }
    }

    /// <summary>
    /// Sends a SteamAutoLogout notification to the frontend.
    /// Used when credentials are invalidated.
    /// </summary>
    private void NotifyAutoLogout(string message, string reason)
    {
        _notifications.NotifyAllFireAndForget(SignalREvents.SteamAutoLogout, new
        {
            message,
            reason,
            replacementCount = 0,
            timestamp = DateTime.UtcNow
        });
    }

    /// <summary>
    /// Fails any pending connection/login TaskCompletionSources with the given exception.
    /// Used during disconnection, cancellation, and error handling to unblock waiting code.
    /// </summary>
    private void FailConnectionTasks(Exception exception)
    {
        _connectedTcs?.TrySetException(exception);
        _loggedOnTcs?.TrySetException(exception);
    }

    /// <summary>
    /// Fetches product info for a batch of app IDs from Steam PICS and returns the callbacks for the caller to process.
    /// Steam answers an account with the text of a few hundred apps in half an hour, on a new session too, and with
    /// the hash of every app. So an account's texts are read by hash, and what Steam still sends it in full is left for
    /// the apps that address does not serve. An app whose text could not be read either way keeps an empty one.
    /// </summary>
    private async Task<IReadOnlyList<SteamApps.PICSProductInfoCallback>> FetchProductInfoBatchAsync(
        uint[] appIds, CancellationToken cancellationToken)
    {
        _askedApps.UnionWith(appIds);
        bool anonymous = UseAnonymousSession();
        if (anonymous)
        {
            if (_appsThisSession + appIds.Length > AppsPerSession)
            {
                await EnsureSessionAsync(cancellationToken, forceReconnect: true, expectedVersion: Interlocked.Read(ref _sessionVersion));
                _appsThisSession = 0;
            }
            _appsThisSession += appIds.Length;
        }

        IReadOnlyList<SteamApps.PICSProductInfoCallback> answer = await RequestAppsAsync(appIds, hashesOnly: !anonymous, cancellationToken);
        _askedApps.ExceptWith(answer.SelectMany(callback => callback.UnknownApps));

        List<SteamApps.PICSProductInfoCallback.PICSProductInfo> withoutText = answer
            .SelectMany(callback => callback.Apps.Values).Where(IsUnread).ToList();
        if (withoutText.Count == 0) return answer;

        await DownloadTextsAsync(withoutText, cancellationToken);
        uint[] unread = withoutText.Where(IsUnread).Select(app => app.ID).ToArray();
        return unread.Length == 0
            ? answer
            : [.. answer, .. await RequestAppsAsync(unread, hashesOnly: false, cancellationToken)];
    }

    /// <summary>Steam names the hash of a text it did not send. An app without a hash has no text to read.</summary>
    private static bool IsUnread(SteamApps.PICSProductInfoCallback.PICSProductInfo app) =>
        app.KeyValues.Children.Count == 0 && app.SHAHash is { Length: > 0 };

    /// <summary>
    /// The apps this scan asked for and could not read. The depot file keeps them for the next scan, because Steam
    /// lists an app as changed only once.
    /// </summary>
    private HashSet<uint> UnreadApps() => [.. _askedApps.Except(_scannedApps)];

    /// <summary>
    /// The depots the owner rule could not decide about in this scan. One game lists such a depot, and either the app
    /// that lends it or another app, which may list it too, could not be read. That other app holds no depot back when an
    /// earlier scan could not read it either, and a depot the table held under the lending app or the game stays there.
    /// </summary>
    private List<UndecidedDepot> UndecidedDepots()
    {
        HashSet<uint> unreadApps = UnreadApps();
        HashSet<uint> newlyUnreadApps = [.. unreadApps.Except(_pendingBefore)];
        return _scanDepotListings
            .Where(depot => depot.Value is { DefiningOwnerAppId: not 0, FirstGameAppId: not 0, HasMultipleGames: false }
                && (unreadApps.Contains(depot.Value.DefiningOwnerAppId) || WaitsForAnotherApp(depot.Key, depot.Value)))
            .Select(depot => new UndecidedDepot(depot.Key, depot.Value.DefiningOwnerAppId, depot.Value.FirstGameAppId))
            .ToList();

        bool WaitsForAnotherApp(uint depotId, ScanDepotListing listing)
        {
            uint storedOwner = _storedOwners.GetValueOrDefault(depotId);
            return !KeepsLentDepots(listing.DefiningOwnerAppId)
                && storedOwner != listing.DefiningOwnerAppId
                && storedOwner != listing.FirstGameAppId
                && newlyUnreadApps.Any(appId => appId != listing.FirstGameAppId);
        }
    }

    /// <summary>
    /// Reads app texts by their hash, from the address Steam's own client reads them at, into the answers themselves.
    /// Tries again after a pause when a download fails, and throws when the address does not answer at all.
    /// </summary>
    private async Task DownloadTextsAsync(
        List<SteamApps.PICSProductInfoCallback.PICSProductInfo> apps, CancellationToken cancellationToken)
    {
        using HttpClient client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        for (int attempt = 1; ; attempt++)
        {
            ServiceUnavailableException? failure = null;
            int failedInARow = 0;
            await Parallel.ForEachAsync(
                apps.Where(IsUnread),
                new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken },
                async (app, cancellationToken) =>
                {
                    // So many failures in a row mean the address is down, not one text.
                    if (Volatile.Read(ref failedInARow) >= AppBatchSize) return;
                    try
                    {
                        using var request = new HttpRequestMessage(
                            HttpMethod.Get,
                            $"https://clientconfig.akamai.steamstatic.com/appinfo/{app.ID}/sha/{Convert.ToHexStringLower(app.SHAHash!)}.txt.gz");
                        string host = request.RequestUri!.Host;
                        using HttpResponseMessage response = await client.SendToHostAsync(request, cancellationToken);
                        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                        {
                            throw new ServiceUnavailableException($"{host} answered {(int)response.StatusCode}.")
                            {
                                StageKey = HttpClientExtensions.HostUnreachableStageKey,
                                Context = new Dictionary<string, object?> { ["host"] = host }
                            };
                        }

                        Interlocked.Exchange(ref failedInARow, 0);
                        if (response.StatusCode == HttpStatusCode.NotFound) return;

                        await using var unzipped = new GZipStream(await response.Content.ReadAsStreamAsync(cancellationToken), CompressionMode.Decompress);
                        using var buffer = new MemoryStream();
                        await unzipped.CopyToAsync(buffer, cancellationToken);
                        byte[] text = buffer.ToArray();
                        // The hash leaves out the zero byte at the end, and SteamKit2 reads its own answers without it too.
                        int length = text.AsSpan().TrimEnd((byte)0).Length;
#pragma warning disable CA5350 // Steam names each text by its SHA-1.
                        if (SHA1.HashData(text.AsSpan(0, length)).AsSpan().SequenceEqual(app.SHAHash))
#pragma warning restore CA5350
                        {
                            app.KeyValues.ReadAsText(new MemoryStream(text, 0, length));
                        }
                    }
                    catch (ServiceUnavailableException ex)
                    {
                        failure = ex;
                        Interlocked.Increment(ref failedInARow);
                    }
                    catch (InvalidDataException ex)
                    {
                        _logger.LogWarning(ex, "The app info of app {AppId} came damaged", app.ID);
                    }
                });
            if (failure is null) return;
            if (attempt == MaxBatchConnectionRetries)
            {
                if (failedInARow >= AppBatchSize) throw failure;
                return;
            }
            _logger.LogWarning(failure, "Some app texts could not be downloaded (attempt {Attempt}/{MaxAttempts})", attempt, MaxBatchConnectionRetries);
            await Task.Delay(_textRetryPause, cancellationToken);
        }
    }

    /// <summary>
    /// Asks Steam for the access tokens of a batch of app IDs and then for the apps, with their texts or with
    /// <paramref name="hashesOnly"/> for their hashes alone. A batch of hashes can leave more apps to ask for in full
    /// than one such request takes, so it goes out in parts.
    /// </summary>
    private async Task<IReadOnlyList<SteamApps.PICSProductInfoCallback>> RequestAppsAsync(
        uint[] appIds, bool hashesOnly, CancellationToken cancellationToken)
    {
        var callbacks = new List<SteamApps.PICSProductInfoCallback>();
        foreach (uint[] part in appIds.Chunk(hashesOnly ? HashBatchSize : AppBatchSize))
        {
            callbacks.AddRange(await RunPicsWithRecoveryAsync(async () =>
            {
                AsyncJob<SteamApps.PICSTokensCallback> tokensJob = _steamApps!.PICSGetAccessTokens(part, Enumerable.Empty<uint>());
                SteamApps.PICSTokensCallback tokens = await WaitForCallbackAsync(tokensJob, cancellationToken);

                var appRequests = new List<SteamApps.PICSRequest>(part.Length);
                foreach (uint appId in part)
                {
                    var request = new SteamApps.PICSRequest(appId);
                    if (tokens.AppTokens.TryGetValue(appId, out ulong token))
                        request.AccessToken = token;
                    appRequests.Add(request);
                }

                AsyncJobMultiple<SteamApps.PICSProductInfoCallback> productJob = _steamApps.PICSGetProductInfo(
                    appRequests, Enumerable.Empty<SteamApps.PICSRequest>(), metaDataOnly: hashesOnly);
                return await WaitForProductInfoAsync(productJob, cancellationToken);
            }, "PICS batch", cancellationToken));
        }

        return callbacks;
    }

    /// <summary>
    /// Runs a PICS operation, re-establishing the session and retrying (bounded) when the
    /// connection drops or the CM drops the in-flight job - the job dies with the connection
    /// either way, so the operation is re-issued instead of its data being silently skipped.
    /// Recovery rotates an unchanged connection after a dropped job, but reuses a replacement
    /// established by another session transition. A rejected re-logon
    /// (SteamLogonException) is not retried here - it propagates as session-fatal.
    /// </summary>
    private async Task<T> RunPicsWithRecoveryAsync<T>(Func<Task<T>> operation, string operationName, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long sessionVersion = await EnsureSessionAsync(cancellationToken);
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is SteamConnectionLostException or AsyncJobFailedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A Steam sign-in replaces the session this request shares at each of its steps (a new client or a new
                // connection for a credentials poll, a fresh logon after it), so a connection it dropped is not this request's failure
                // and spends none of its attempts; the retries it causes end when the sign-in does.
                var signInActive = Volatile.Read(ref _loginActive) == 1;
                if (!signInActive && attempt >= MaxBatchConnectionRetries) throw;
                var sessionChanged = sessionVersion != Interlocked.Read(ref _sessionVersion);
                if (sessionChanged)
                {
                    _logger.LogInformation(
                        "Steam session changed during {Operation} - retrying on the replacement session (attempt {Attempt}/{MaxAttempts})",
                        operationName, attempt, MaxBatchConnectionRetries);
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Steam connection lost during {Operation} - re-establishing session and retrying (attempt {Attempt}/{MaxAttempts})",
                        operationName, attempt, MaxBatchConnectionRetries);
                }

                if (_picsCrawlRunning && !sessionChanged)
                {
                    await SendDepotMappingProgressAsync(
                        isReconnecting: true,
                        reconnectAttempt: attempt);
                }

                await EnsureSessionAsync(cancellationToken, forceReconnect: !sessionChanged, expectedVersion: sessionVersion);
                if (signInActive)
                {
                    attempt--;
                }
            }
        }
    }

    /// <summary>
    /// Gets the current PICS change number from Steam. An answer of 0 names none, so it is asked for again as a
    /// dropped request is.
    /// Requires an active connection (_steamApps must be non-null).
    /// </summary>
    private async Task<uint> GetPicsChangeNumberAsync(CancellationToken cancellationToken)
    {
        return await RunPicsWithRecoveryAsync(async () =>
        {
            var job = _steamApps!.PICSGetChangesSince(0, false, false);
            SteamApps.PICSChangesCallback changes = await WaitForCallbackAsync(job, cancellationToken);
            if (changes.CurrentChangeNumber == 0) throw new AsyncJobFailedException("Steam named no change number");
            return changes.CurrentChangeNumber;
        }, "PICS change number check", cancellationToken);
    }

    /// <summary>
    /// Check if service is ready
    /// </summary>
    public bool IsReady => _isLoggedOn && _steamClient?.IsConnected == true && _depotToAppMappings.Count > 0 && !IsRebuildRunning;

    public bool IsRebuildRunning => Interlocked.CompareExchange(ref _rebuildActive, 0, 0) == 1;

    /// <summary>
    /// The measured figures behind an abandoned scheduled scan, or null while incremental is viable.
    /// The schedules list reads this so the Steam Game Mapping card can offer the "Full Scan Required"
    /// prompt again after the user canceled it, without inventing a change gap of its own.
    /// </summary>
    public FullScanRequirement? PendingFullScan => _automaticScanSkipped
        ? new FullScanRequirement
        {
            ChangeGap = _skippedScanChangeGap,
            EstimatedAppsToScan = _skippedScanEstimatedApps
        }
        : null;

    /// <summary>
    /// Get or set the automatic scan mode: true (incremental), false (full), "hybrid" (incremental
    /// until the last full crawl is a week old, then one full crawl), or "github" (PICS updates only)
    /// </summary>
    public object CrawlIncrementalMode
    {
        get => _crawlIncrementalMode;
        set
        {
            lock (_crawlModeLock)
            {
                // Stored first, so a refused save leaves the mode in use as it was.
                _stateService.SetCrawlIncrementalMode(value);
                _crawlIncrementalMode = value;
            }

            PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.DepotCrawlModeChanged));

            var modeStr = CrawlModeLabel(value);
            _logger.LogInformation("Saved crawl mode to state: {Mode}", modeStr);
        }
    }

    /// <summary>
    /// Convert crawl mode object to string representation
    /// </summary>
    private string CrawlModeLabel(object mode)
    {
        if (mode is bool b)
        {
            return b ? "Incremental" : "Full";
        }

        // Handle JsonElement (from JSON deserialization when target type is object)
        if (mode is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.True)
            {
                return "Incremental";
            }
            if (jsonElement.ValueKind == JsonValueKind.False)
            {
                return "Full";
            }
            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                var jsonName = jsonElement.GetString();
                if (jsonName == "github")
                {
                    return "GitHub";
                }
                if (jsonName == "hybrid")
                {
                    return "Hybrid";
                }
            }
        }

        var name = mode?.ToString();
        if (name == "github")
        {
            return "GitHub";
        }
        if (name == "hybrid")
        {
            return "Hybrid";
        }

        // Default to Incremental if mode is not recognized
        _logger.LogWarning("Unrecognized crawl mode: {Mode}, defaulting to Incremental", mode);
        return "Incremental";
    }

    /// <summary>
    /// Check if crawl mode is incremental (true or not github). Hybrid resolves to the run it takes
    /// this time, so callers get the same answer whether the mode names a run or picks one.
    /// </summary>
    internal static bool IsIncrementalMode(object mode, DateTime? lastFullCrawlUtc, DateTime nowUtc)
    {
        if (mode is bool b)
        {
            return b;
        }

        // Handle JsonElement (from JSON deserialization when target type is object)
        if (mode is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.True)
            {
                return true;
            }
            if (jsonElement.ValueKind == JsonValueKind.False)
            {
                return false;
            }
            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                return IsIncrementalMode(jsonElement.GetString(), lastFullCrawlUtc, nowUtc);
            }
        }

        return IsIncrementalMode(mode?.ToString(), lastFullCrawlUtc, nowUtc);
    }

    private static bool IsIncrementalMode(string? mode, DateTime? lastFullCrawlUtc, DateTime nowUtc)
    {
        if (mode == "github")
        {
            return false;
        }

        if (mode == "hybrid")
        {
            // A hybrid week crawls incrementally until the last full crawl is a week old, then runs
            // one full crawl and re-anchors on it. The decision reads a timestamp rather than a tally
            // of runs so that a tick missed while the container was down still lands the full crawl
            // on the next tick instead of shifting the week, and a restart changes nothing. With no
            // full crawl recorded there is no baseline to build on, so the first run is a full one.
            return lastFullCrawlUtc.HasValue && nowUtc - lastFullCrawlUtc.Value < TimeSpan.FromDays(7);
        }

        return true;
    }

    /// <summary>
    /// Check if crawl mode is GitHub (PICS updates only)
    /// </summary>
    private bool IsGithubMode(object mode)
    {
        // Handle JsonElement (from JSON deserialization when target type is object)
        if (mode is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                return jsonElement.GetString() == "github";
            }
            return false;
        }

        return mode?.ToString() == "github";
    }

    /// <summary>
    /// Get current depot mapping count (always from database for accuracy)
    /// </summary>
    public async Task<int> GetDepotMappingCountAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scopedDb = _scopeFactory.CreateScopedDbContext();

            return await scopedDb.DbContext.SteamDepotMappings.CountAsync(cancellationToken);
        }
        // A canceled caller is not a failed count: answering 0 here would show an empty depot table.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query database for depot mapping count");
            return 0;
        }
    }

    public SteamPicsProgress GetProgress()
    {
        var crawlInterval = ConfiguredInterval;
        // If never crawled, treat "now" as the reference point so the next crawl is a
        // full interval out. Use a local — never mutate _lastCrawlTime from this getter:
        // it must stay MinValue so LastCrawlTime below correctly reports null, and reading
        // progress should not have the side effect of seeding a fake crawl time.
        var effectiveCrawlTime = _lastCrawlTime == DateTime.MinValue ? DateTime.UtcNow : _lastCrawlTime;
        var timeSinceLastCrawl = DateTime.UtcNow - effectiveCrawlTime;
        var nextCrawlIn = TimeSpan.FromTicks(Math.Max(0, (crawlInterval - timeSinceLastCrawl).Ticks)); // Clamp to zero if negative

        var totalMappings = _depotToAppMappings.Count;
        var newMappingsInSession = Math.Max(0, totalMappings - _sessionStartDepotCount);

        // Check if Web API is available (V2 or V1 with key) for Full/Incremental scans
        var isWebApiAvailable = _steamWebApiService.IsAvailableCached();

        return new SteamPicsProgress
        {
            IsProcessing = IsRebuildRunning,
            Status = _currentStatus,
            TotalApps = _totalAppsToProcess,
            ProcessedApps = _processedApps,
            TotalBatches = _totalBatches,
            ProcessedBatches = _processedBatches,
            ProgressPercent = _totalBatches > 0 ? (_processedBatches * 100.0 / _totalBatches) : 0,
            DepotMappingsFound = totalMappings,
            DepotMappingsFoundInSession = newMappingsInSession,
            IsReady = IsReady,
            LastCrawlTime = _lastCrawlTime == DateTime.MinValue ? (DateTime?)null : _lastCrawlTime,
            NextCrawlIn = nextCrawlIn.TotalSeconds, // Return as a number (total seconds) instead of TimeSpan object
            CrawlIntervalHours = crawlInterval.TotalHours,
            CrawlIncrementalMode = _crawlIncrementalMode,
            LastScanWasForced = _lastScanWasForced,
            AutomaticScanSkipped = _automaticScanSkipped,
            IsConnected = _steamClient?.IsConnected == true,
            IsLoggedOn = _isLoggedOn && HasReadableSteamLogin, // Only true if both connected AND using authenticated mode
            ErrorMessage = _lastErrorMessage,
            IsWebApiAvailable = isWebApiAvailable, // True if V2 is active OR V1 is configured with API key
            OperationId = _currentPicsOperationId
        };
    }

    /// <summary>
    /// Check if Steam Web API is available (V2 or V1 with key configured)
    /// Required for full PICS scans to enumerate all app IDs
    /// </summary>
    public bool IsWebApiAvailable()
    {
        return _steamWebApiService.IsAvailableCached();
    }

}
