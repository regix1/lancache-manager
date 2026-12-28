// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text;
using System.Text.Json;
using LancacheManager.Models;
using LancacheManager.Models.ApiRequests;
using LancacheManager.Configuration;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Security;


namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for system-wide operations and configuration
/// Handles system config, state, setup status, and maintenance operations
/// </summary>
[ApiController]
[Route("api/system")]
[Authorize]
public class SystemController : ControllerBase
{
    private readonly StateService _stateService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SystemController> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly CacheClearingService _cacheClearingService;
    private readonly SteamKit2Service _steamKit2Service;
    private readonly DatasourceService _datasourceService;
    private readonly ISignalRNotificationService _notifications;
    private readonly UserPreferencesService _userPreferencesService;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly NginxLogRotationService _nginxLogRotationService;
    private readonly CacheManagementService _cacheManagementService;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly AccountClaimWindow _claimWindow;

    // Names the clock change inside DefaultGuestPreferencesChanged, alongside the single-field keys the
    // same event has always carried. A listener reads this to know the payload holds a whole clock and
    // the one it replaced rather than one field's new value.
    private const string DefaultGuestClockKey = "clock";

    // Held across the store and the start of its push, so pushes start in the order the values were stored;
    // otherwise two saves together can leave every screen on the value the server no longer holds. The save
    // never waits for the push to end.
    private static readonly SemaphoreSlim _defaultGuestPreferencesWriteLock = new(1, 1);

    public SystemController(
        StateService stateService,
        IConfiguration configuration,
        ILogger<SystemController> logger,
        IPathResolver pathResolver,
        CacheClearingService cacheClearingService,
        SteamKit2Service steamKit2Service,
        DatasourceService datasourceService,
        ISignalRNotificationService notifications,
        UserPreferencesService userPreferencesService,
        DatasourceCapabilityService capabilityService,
        NginxLogRotationService nginxLogRotationService,
        CacheManagementService cacheManagementService,
        IDbContextFactory<AppDbContext> dbContextFactory,
        AccountClaimWindow claimWindow)
    {
        _capabilityService = capabilityService;
        _stateService = stateService;
        _configuration = configuration;
        _logger = logger;
        _pathResolver = pathResolver;
        _cacheClearingService = cacheClearingService;
        _steamKit2Service = steamKit2Service;
        _datasourceService = datasourceService;
        _notifications = notifications;
        _userPreferencesService = userPreferencesService;
        _nginxLogRotationService = nginxLogRotationService;
        _cacheManagementService = cacheManagementService;
        _dbContextFactory = dbContextFactory;
        _claimWindow = claimWindow;
    }

    /// <summary>
    /// Gets the system configuration.
    /// </summary>
    /// <remarks>
    /// This is a public endpoint, needed for app initialization before authentication.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("config")]
    [ProducesResponseType(typeof(SystemConfigResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<SystemConfigResponse>> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        // Where the cache, the logs and the data directory live is told to an account holder and to
        // nobody else; a guest holds a session but no account. The app loads this response before any
        // session exists, so the route stays anonymous and only the filesystem layout and its
        // writability are withheld. Read once into a local because the datasource projection below
        // runs its branches concurrently.
        var isAccountHolder = HttpContext.GetUserSession()?.SessionType.IsAccountHolder() == true;

        // Until setup completes, the setup wizard reads the datasource list before anyone can sign in
        // (an environment Password or ApiKeyPassword install with no account shows the wizard with no
        // session), so the list stays as served today until then. After setup, a caller with no
        // session gets the time zone and the response defaults, and the cache-size reads are skipped.
        var withholdFromCaller = HttpContext.GetUserSession() is null && _stateService.GetSetupCompleted();
        if (withholdFromCaller)
        {
            return Ok(new SystemConfigResponse { TimeZone = ServerTimeZone.IanaId(_configuration) });
        }

        var datasources = _datasourceService.GetDatasources();
        var defaultDatasource = _datasourceService.GetDefaultDatasource();
        var cacheSizeResolutions = (await _cacheManagementService.GetDatasourceCacheSizeResolutionsAsync(cancellationToken))
            .ToDictionary(resolution => resolution.DatasourceName, StringComparer.OrdinalIgnoreCase);
        // Enabled-only resolutions exclude disabled datasources; surface their persisted manual
        // override directly so a stored size is not hidden as "full disk" while a datasource is off.
        var cacheSizeOverrides = new Dictionary<string, long>(
            _stateService.GetDatasourceCacheSizeOverrides(), StringComparer.OrdinalIgnoreCase);
        var datasourceDtos = await Task.WhenAll(datasources.Select(async ds =>
        {
            // The capabilities come from the sources on the log mount, which a stalled mount never lists. The
            // reopen advice lists the same folder, so the two listings run side by side and a slow mount is
            // waited on once, not once per listing.
            Task<DatasourceCapabilities> capabilitiesRead = _capabilityService.GetCapabilitiesAsync(ds, cancellationToken);
            Task<NginxReopenAvailability> nginxReopenRead = _nginxLogRotationService.GetNginxReopenAvailabilityAsync(ds, cancellationToken);
            DatasourceCapabilities? capabilities = null;
            NginxReopenAvailability? nginxReopen = null;
            bool logsNotAnswering = false;
            try
            {
                await Task.WhenAll(capabilitiesRead, nginxReopenRead);
                capabilities = await capabilitiesRead;
                nginxReopen = await nginxReopenRead;
            }
            catch (ServiceUnavailableException error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logsNotAnswering = true;
                _logger.LogWarning("Log directory for datasource '{Name}' did not answer: {Error}", ds.Name, error.Message);
            }
            var cacheSize = cacheSizeResolutions.GetValueOrDefault(ds.Name)
                ?? (cacheSizeOverrides.TryGetValue(ds.Name, out var storedOverride) && storedOverride > 0
                    ? new DatasourceCacheSizeResolution(ds.Name, storedOverride, storedOverride, CacheSizeSource.Manual)
                    : new DatasourceCacheSizeResolution(ds.Name, null, 0, CacheSizeSource.FullDisk));
            // One read of each folder's access, so the flags of one row come from one state.
            var cacheAccess = ds.CacheWriteAccess;
            var logsAccess = ds.LogsWriteAccess;
            return new DatasourceInfoDto
            {
                Name = ds.Name,
                CachePath = isAccountHolder ? ds.CachePath : string.Empty,
                LogsPath = isAccountHolder ? ds.LogPath : string.Empty,
                CacheWritable = isAccountHolder && cacheAccess == DirectoryWriteAccess.Writable,
                CacheDiskFull = isAccountHolder && cacheAccess == DirectoryWriteAccess.DiskFull,
                LogsWritable = isAccountHolder && logsAccess == DirectoryWriteAccess.Writable,
                LogsDiskFull = isAccountHolder && logsAccess == DirectoryWriteAccess.DiskFull,
                Enabled = ds.Enabled,
                CacheSizeOverrideBytes = cacheSize.OverrideBytes,
                ResolvedCacheSizeBytes = cacheSize.ResolvedBytes,
                CacheSizeSource = cacheSize.Source.ToWireValue(),
                SchemeOverride = ds.SchemeOverride.ToWireValue(),
                CacheKeyScheme = logsNotAnswering ? "unknown" : DatasourceCapabilityService.GetSchemeWireValue(capabilities!),
                CapabilityDenialReason = logsNotAnswering ? null : capabilities!.DenialReason,
                Layout = ds.Layout,
                SourceCount = ds.LogSourceStems.Count,
                CanMapLogicalObjects = !logsNotAnswering && capabilities!.CanMapLogicalObjects,
                CanClearWholeCacheRoot = logsNotAnswering || capabilities!.CanClearWholeCacheRoot,
                NginxReopenAvailable = !logsNotAnswering && nginxReopen!.Available,
                NginxReopenRequirement = logsNotAnswering ? NginxReopenRequirement.Unknown : nginxReopen!.Requirement,
                NginxReopenCheckOnAction = !logsNotAnswering && nginxReopen!.CheckOnAction,
                NginxReopenHint = logsNotAnswering || nginxReopen!.Hint == NginxReopenHint.None
                    ? null
                    : nginxReopen.Hint,
                LogsNotAnswering = logsNotAnswering
            };
        }));

        // With no datasource resolved, both folder flags are read from the mounts side by side so
        // two slow or stalled mounts cost one limit instead of stacking past the client timeout.
        bool cacheWritable = false;
        bool logsWritable = false;
        if (isAccountHolder)
        {
            if (defaultDatasource is not null)
            {
                cacheWritable = defaultDatasource.CacheWritable;
                logsWritable = defaultDatasource.LogsWritable;
            }
            else
            {
                Task<bool> cacheWritableRead = LogMount.AskAsync(
                    _pathResolver.IsCacheWritable,
                    _pathResolver.GetCacheDirectory(),
                    MountKind.Cache,
                    cancellationToken);
                Task<bool> logsWritableRead = LogMount.AskAsync(
                    _pathResolver.IsLogsWritable,
                    _pathResolver.GetLogsDirectory(),
                    cancellationToken);
                bool[] writable = await Task.WhenAll(cacheWritableRead, logsWritableRead);
                cacheWritable = writable[0];
                logsWritable = writable[1];
            }
        }

        SteamAuthMode steamAuthMode = SteamAuthMode.Anonymous;
        try
        {
            steamAuthMode = _stateService.GetSteamAuthMode() ?? SteamAuthMode.Anonymous;
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or IOException)
        {
            // Every page loads with this answer, so a saved Steam login that cannot be read must not refuse it.
            _logger.LogWarning(ex, "The saved Steam login could not be read; the settings answer says anonymous");
        }

        return Ok(new SystemConfigResponse
        {
            // Use first datasource paths for backward compatibility, or fall back to PathResolver
            CachePath = isAccountHolder ? (defaultDatasource?.CachePath ?? _pathResolver.GetCacheDirectory()) : string.Empty,
            LogsPath = isAccountHolder ? (defaultDatasource?.LogPath ?? _pathResolver.GetLogsDirectory()) : string.Empty,
            DataPath = isAccountHolder ? _pathResolver.GetDataDirectory() : string.Empty,
            CacheDeleteMode = _cacheClearingService.GetDeleteMode(),
            SteamAuthMode = steamAuthMode,
            TimeZone = ServerTimeZone.IanaId(_configuration),
            // Use cached permission flags maintained by DirectoryPermissionMonitor.
            CacheWritable = cacheWritable,
            LogsWritable = logsWritable,
            // Include all datasources with their layout + capability evidence.
            DataSources = datasourceDtos.ToList()
        });
    }

    /// <summary>
    /// Checks directory permissions and docker socket availability.
    /// </summary>
    [Authorize]
    [HttpGet("permissions")]
    [ProducesResponseType(typeof(SystemPermissionsResponse), StatusCodes.Status200OK)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing public method name is retained for API compatibility.")]
    public async Task<ActionResult<SystemPermissionsResponse>> GetPermissions(CancellationToken cancellationToken = default)
    {
        var defaultDatasource = _datasourceService.GetDefaultDatasource();
        var cachePath = defaultDatasource?.CachePath ?? _pathResolver.GetCacheDirectory();
        var logPath = defaultDatasource?.LogPath ?? _pathResolver.GetLogsDirectory();
        // One read of each folder's access, so Writable, DiskFull and ReadOnly come from one state.
        var cacheAccess = defaultDatasource?.CacheWriteAccess;
        var logsAccess = defaultDatasource?.LogsWriteAccess;

        // Start both mount asks side by side so two stalled mounts cost one limit instead of
        // stacking past the page's 15 s abort.
        Task<(bool Exists, bool Writable)> cacheRead = LogMount.AskAsync(() =>
        {
            bool exists = Directory.Exists(cachePath);
            return (exists, exists && (cacheAccess is { } cacheStored ? cacheStored == DirectoryWriteAccess.Writable : _pathResolver.IsCacheWritable()));
        }, cachePath, MountKind.Cache, cancellationToken);
        Task<(bool Exists, bool Writable)> logsRead = LogMount.AskAsync(() =>
        {
            bool exists = Directory.Exists(logPath);
            return (exists, exists && (logsAccess is { } logsStored ? logsStored == DirectoryWriteAccess.Writable : _pathResolver.IsLogsWritable()));
        }, logPath, cancellationToken);

        // Wait for both asks together so neither task's exception goes unobserved when one cancels
        // or fails while the other faults with ServiceUnavailableException.
        try
        {
            await Task.WhenAll(cacheRead, logsRead);
        }
        catch (ServiceUnavailableException)
        {
            // Each mount's result is read individually below so one stalled mount still degrades
            // to missing while the other folder and the Docker flag answer.
        }

        bool cacheExists;
        bool cacheWritable;
        try
        {
            (cacheExists, cacheWritable) = await cacheRead;
        }
        catch (ServiceUnavailableException)
        {
            // A cache mount that does not answer reads as a missing cache folder so every guest
            // page reading this route for the Docker flag still answers.
            cacheExists = false;
            cacheWritable = false;
        }
        bool logsExists;
        bool logsWritable;
        try
        {
            (logsExists, logsWritable) = await logsRead;
        }
        catch (ServiceUnavailableException)
        {
            // A log mount that does not answer reads as a missing log folder, as the log page reads do; the
            // Docker flag every guest page reads from this route still answers.
            logsExists = false;
            logsWritable = false;
        }
        var dockerSocketAvailable = _pathResolver.IsDockerSocketAvailable();
        // Every guest page reads this route for the Docker flag; the folders and their writability are
        // told to an account holder only, as GetConfigAsync does.
        var isAccountHolder = HttpContext.GetUserSession()?.SessionType.IsAccountHolder() == true;
        // A full disk refuses writes for want of space, not for its permissions, so it is not read-only.
        var cacheDiskFull = cacheExists && cacheAccess == DirectoryWriteAccess.DiskFull;
        var logsDiskFull = logsExists && logsAccess == DirectoryWriteAccess.DiskFull;

        return Ok(new SystemPermissionsResponse
        {
            Cache = new DirectoryPermission
            {
                Path = isAccountHolder ? cachePath : string.Empty,
                Exists = cacheExists,
                Writable = isAccountHolder && cacheWritable,
                ReadOnly = isAccountHolder && cacheExists && !cacheWritable && !cacheDiskFull,
                DiskFull = isAccountHolder && cacheDiskFull
            },
            Logs = new DirectoryPermission
            {
                Path = isAccountHolder ? logPath : string.Empty,
                Exists = logsExists,
                Writable = isAccountHolder && logsWritable,
                ReadOnly = isAccountHolder && logsExists && !logsWritable && !logsDiskFull,
                DiskFull = isAccountHolder && logsDiskFull
            },
            DockerSocket = new DockerSocketPermission
            {
                Available = dockerSocketAvailable
            }
        });
    }

    /// <summary>
    /// Gets the setup status.
    /// </summary>
    /// <remarks>
    /// This is a public endpoint, needed for AuthenticationModal before authentication.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("setup")]
    [ProducesResponseType(typeof(SetupStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<SetupStatusResponse> GetSetupStatus()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";

        var state = _stateService.GetState();
        var isCompleted = state.SetupCompleted;
        var hasProcessedLogs = state.HasProcessedLogs;

        var mode = Environment.GetEnvironmentVariable("POSTGRES_MODE") ?? "embedded";
        var hasEnvPassword = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POSTGRES_PASSWORD"));
        var hasEnvHost = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POSTGRES_HOST"));
        var credentialsFilePath = _pathResolver.GetPostgresCredentialsPath();

        // External mode needs both a host and a password; embedded only needs the password
        // (the host is the fixed Unix socket).
        bool hasEnvCredentials = hasEnvPassword && (mode != "external" || hasEnvHost);
        bool hasCredentialsFile;
        try
        {
            // With credentials in the environment the file only adds detail below, so a refusal may read as "none".
            hasCredentialsFile = hasEnvCredentials
                ? System.IO.File.Exists(credentialsFilePath)
                : FilePresence.IsThere(credentialsFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Asking for new credentials here would open the form that writes over the saved ones. Anyone can
            // read this answer, so the path and the system's reason go to the log only.
            _logger.LogWarning(ex, "Could not check for the Postgres credentials file {Path}", credentialsFilePath);
            ErrorResponse error = ApiResponse.Error("The saved database credentials could not be read.");
            error.StatusCode = StatusCodes.Status503ServiceUnavailable;
            error.StageKey = "errors.setup.credentialsUnreadable";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, error);
        }

        bool needsPostgresCredentials = !hasEnvCredentials && !hasCredentialsFile;

        // Answered outside the signed-in block below on purpose: the app reads this response before
        // any session exists, and an installation upgrading from a build that had no accounts owns
        // none, so a flag only a signed-in caller could see would be invisible exactly when it
        // decides whether the wizard opens at account creation. An unreachable database leaves it
        // unknown rather than failing the response, because this is also the route a broken install
        // reads to find its way to the credentials step, and answering "no account" there would send
        // it to a step that cannot save.
        bool? accountExists;
        try
        {
            using var context = _dbContextFactory.CreateDbContext();
            accountExists = context.UserAccounts.Any();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not read the accounts table, so the setup status reports an unknown account state");
            accountExists = null;
        }

        string? postgresHost = null;
        int? postgresPort = null;
        string? postgresDatabase = null;
        string? postgresUser = null;

        // Where the database lives is told to an account holder and to nobody else; a guest holds a
        // session but no account. The completion answer above is read before any session exists, so
        // it stays anonymous while the connection target does not.
        if (HttpContext.GetUserSession()?.SessionType.IsAccountHolder() == true)
        {
            // Surface the configured external-mode target for the info screen, without
            // ever exposing the password. Pulls from env first; falls back to the
            // credentials file when the UI was used to enter creds.
            postgresDatabase = Environment.GetEnvironmentVariable("POSTGRES_DB");
            postgresUser = Environment.GetEnvironmentVariable("POSTGRES_USER");

            if (mode == "external")
            {
                postgresHost = Environment.GetEnvironmentVariable("POSTGRES_HOST");
                var envPort = Environment.GetEnvironmentVariable("POSTGRES_PORT");
                if (int.TryParse(envPort, out var parsedPort))
                    postgresPort = parsedPort;

                if ((string.IsNullOrEmpty(postgresHost) || postgresPort is null || string.IsNullOrEmpty(postgresDatabase))
                    && hasCredentialsFile)
                {
                    try
                    {
                        var json = System.IO.File.ReadAllText(credentialsFilePath);
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        if (string.IsNullOrEmpty(postgresHost) && root.TryGetProperty("host", out var hostElement))
                            postgresHost = hostElement.GetString();
                        if (postgresPort is null && root.TryGetProperty("port", out var portElement))
                        {
                            postgresPort = portElement.ValueKind == System.Text.Json.JsonValueKind.Number
                                ? portElement.GetInt32()
                                : (int.TryParse(portElement.GetString(), out var p) ? p : null);
                        }
                        if (string.IsNullOrEmpty(postgresDatabase) && root.TryGetProperty("database", out var dbElement))
                            postgresDatabase = dbElement.GetString();
                        if (string.IsNullOrEmpty(postgresUser) && root.TryGetProperty("username", out var userElement))
                            postgresUser = userElement.GetString();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Postgres credentials file {Path} is unreadable or malformed, so the setup screen falls back to the environment variables and shows less detail",
                            credentialsFilePath);
                    }
                }
            }
            else if (!needsPostgresCredentials)
            {
                // Embedded mode with credentials configured: surface socket path for the info screen.
                postgresHost = "/var/run/postgresql";
                postgresPort = null;
                if (string.IsNullOrEmpty(postgresDatabase))
                    postgresDatabase = "lancache";
                if (string.IsNullOrEmpty(postgresUser))
                    postgresUser = "lancache";
            }
        }

        return Ok(new SetupStatusResponse
        {
            IsCompleted = isCompleted,
            HasProcessedLogs = hasProcessedLogs,
            SetupCompleted = isCompleted, // For backward compatibility
            NeedsPostgresCredentials = needsPostgresCredentials,
            AccountExists = accountExists,
            MainAdminRecoveryAvailable = _claimWindow.IsRecoveryOpen && accountExists == true,
            CurrentSetupStep = state.CurrentSetupStep?.ToWireString(),
            DataSourceChoice = state.DataSourceChoice?.ToWireString(),
            CompletedPlatforms = state.CompletedPlatforms,
            Mode = mode,
            PostgresHost = postgresHost,
            PostgresPort = postgresPort,
            PostgresDatabase = postgresDatabase,
            PostgresUser = postgresUser
        });
    }

    /// <summary>
    /// Updates the setup status.
    /// </summary>
    /// <remarks>
    /// PATCH is the proper method here for partial updates. Request body: { "completed": true }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("setup")]
    [ProducesResponseType(typeof(SetupUpdateResponse), StatusCodes.Status200OK)]
    public ActionResult<SetupUpdateResponse> UpdateSetupStatus([FromBody] UpdateSetupStatusRequest request)
    {
        if (request == null)
        {
            return BadRequest(ApiResponse.Error("Invalid setup update request body"));
        }

        var hasCompleted = request.Completed.HasValue;
        bool hasCurrentSetupStep = request.CurrentSetupStepSent;
        bool hasDataSourceChoice = request.SourceChoiceSent;
        bool hasCompletedPlatforms = request.CompletedPlatformsSent;

        // Reject any SetupStep value that deserialized to Unknown - the converter maps
        // unrecognized wire strings to SetupStep.Unknown rather than throwing, so we have
        // to guard here to match the pre-existing "invalid step" error shape.
        if (hasCurrentSetupStep && request.CurrentSetupStep == SetupStep.Unknown)
        {
            return BadRequest(ApiResponse.Error("Invalid currentSetupStep value"));
        }

        var hasUpdate = false;

        _stateService.UpdateState(state =>
        {
            // Store each wizard field the body holds; a null one is cleared.
            if (hasCurrentSetupStep)
            {
                state.CurrentSetupStep = request.CurrentSetupStep;
                hasUpdate = true;
            }

            if (hasDataSourceChoice)
            {
                state.DataSourceChoice = request.DataSourceChoice;
                hasUpdate = true;
            }

            if (hasCompletedPlatforms)
            {
                state.CompletedPlatforms = request.CompletedPlatforms is null
                    ? null
                    : MergeCompletedPlatforms(state.CompletedPlatforms, request.CompletedPlatforms);
                hasUpdate = true;
            }

            if (hasCompleted)
            {
                // Always clear wizard state fields when completion is explicitly set.
                state.CurrentSetupStep = null;
                state.DataSourceChoice = null;
                state.CompletedPlatforms = null;
                hasUpdate = true;
            }
        });

        // The wizard's platform choice is erased the moment setup completes (see the
        // hasCompleted branch above), so the scheduled scan mode has to be recorded while the
        // choice is still on the wire. Without this an install where the user deliberately picked
        // Steam PICS would silently keep running the GitHub default that a fresh install starts on.
        // Epic, Xbox and Skip are left alone because they say nothing about how Steam depot data
        // should be refreshed. Set through the service rather than the state directly so the
        // running crawler picks the new mode up without a restart.
        if (hasDataSourceChoice)
        {
            if (request.DataSourceChoice == DataSourceChoice.Steam)
            {
                _steamKit2Service.CrawlIncrementalMode = true;
            }
            else if (request.DataSourceChoice == DataSourceChoice.Github)
            {
                _steamKit2Service.CrawlIncrementalMode = "github";
            }
        }

        // Call SetSetupCompleted AFTER UpdateState so the TaskCompletionSource signal
        // fires and unblocks all gated startup services immediately (no restart needed).
        if (hasCompleted)
        {
            _stateService.SetSetupCompleted(request.Completed!.Value);
        }

        if (hasCompleted)
        {
            _logger.LogInformation("Setup status updated: {Completed}", request.Completed!.Value);
            return Ok(new SetupUpdateResponse { Message = "Setup status updated", SetupCompleted = request.Completed.Value });
        }

        if (hasUpdate)
        {
            return Ok(new SetupUpdateResponse
            {
                Message = "Setup status updated",
                SetupCompleted = _stateService.GetSetupCompleted()
            });
        }

        // The body holds none of the fields, so clear the whole wizard state.
        _stateService.UpdateState(state =>
        {
            state.CurrentSetupStep = null;
            state.DataSourceChoice = null;
            state.CompletedPlatforms = null;
        });

        return Ok(new SetupUpdateResponse
        {
            Message = "Wizard state cleared",
            SetupCompleted = _stateService.GetSetupCompleted()
        });
    }

    /// <summary>
    /// Checks whether rsync is available.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("rsync/available")]
    [ProducesResponseType(typeof(RsyncAvailableResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RsyncAvailableResponse>> IsRsyncAvailableAsync(CancellationToken cancellationToken = default)
    {
        bool isAvailable = await _cacheClearingService.IsRsyncAvailableAsync(cancellationToken);
        return Ok(new RsyncAvailableResponse { Available = isAvailable });
    }

    /// <summary>
    /// Sets the cache clearing delete mode.
    /// </summary>
    /// <remarks>
    /// PATCH is the proper method here for configuration updates. Request body:
    /// { "deleteMode": "preserve" | "full" | "rsync" }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("cache-delete-mode")]
    [ProducesResponseType(typeof(CacheDeleteModeResponse), StatusCodes.Status200OK)]
    public ActionResult<CacheDeleteModeResponse> SetCacheDeleteMode([FromBody] SetCacheDeleteModeRequest request)
    {
        _cacheClearingService.SetDeleteMode(request.DeleteMode);
        _logger.LogInformation("Cache delete mode updated to: {Mode}", request.DeleteMode.ToWireString());

        // Other open admin pages still show the mode they loaded until they hear of the save.
        PushOrder.Send(() => _notifications.NotifyAdminAsync(SignalREvents.CacheDeleteModeChanged));

        return Ok(new CacheDeleteModeResponse
        {
            Message = "Cache delete mode updated",
            DeleteMode = request.DeleteMode
        });
    }

    /// <summary>
    /// Gets the cache slice size. A null size means Auto.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("cache-slice-size")]
    [ProducesResponseType(typeof(CacheSliceSizeResponse), StatusCodes.Status200OK)]
    public ActionResult<CacheSliceSizeResponse> GetCacheSliceSize()
    {
        return Ok(new CacheSliceSizeResponse { SliceSizeBytes = _stateService.GetCacheSliceSizeBytes() });
    }

    /// <summary>
    /// Sets the cache slice size.
    /// </summary>
    /// <remarks>
    /// A null size selects Auto. A manual size is a positive whole number of megabytes. Request body:
    /// { "sliceSizeBytes": 8388608 | null }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("cache-slice-size")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetCacheSliceSizeAsync([FromBody] CacheSliceSizeRequest request)
    {
        const long bytesPerMegabyte = 1024L * 1024;
        if (request.SliceSizeBytes is { } bytes && (bytes <= 0 || bytes % bytesPerMegabyte != 0))
        {
            throw new ValidationException("The slice size must be a positive whole number of megabytes.")
            {
                StageKey = "errors.cache.sliceSizeInvalid"
            };
        }

        var changed = false;
        _stateService.UpdateState(state =>
        {
            changed = state.CacheSliceSizeBytes != request.SliceSizeBytes;
            state.CacheSliceSizeBytes = request.SliceSizeBytes;
        });
        _logger.LogInformation("Cache slice size updated to: {SliceSizeBytes}", request.SliceSizeBytes);

        if (changed)
        {
            _cacheManagementService.DiscardKeptCountWork();
        }

        // Other open pages and tabs still show the size they loaded until they hear of the save.
        await _notifications.NotifyAllAsync(SignalREvents.CacheSliceSizeChanged);
        return NoContent();
    }

    /// <summary>
    /// Gets the cache removal mode. Defaults to Thorough on a fresh install.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpGet("cache-removal-mode")]
    [ProducesResponseType(typeof(CacheRemovalModeResponse), StatusCodes.Status200OK)]
    public ActionResult<CacheRemovalModeResponse> GetCacheRemovalMode()
    {
        return Ok(new CacheRemovalModeResponse { Mode = _stateService.GetCacheRemovalMode() });
    }

    /// <summary>
    /// Sets the cache removal mode.
    /// </summary>
    /// <remarks>
    /// Request body: { "mode": "thorough" | "fast" }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("cache-removal-mode")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetCacheRemovalModeAsync([FromBody] CacheRemovalModeRequest request)
    {
        var changed = false;
        _stateService.UpdateState(state =>
        {
            changed = state.CacheRemovalMode != request.Mode;
            state.CacheRemovalMode = request.Mode;
        });
        _logger.LogInformation("Cache removal mode updated to: {Mode}", request.Mode);

        if (changed)
        {
            _cacheManagementService.DiscardKeptCountWork();
        }

        await _notifications.NotifyAllAsync(SignalREvents.CacheRemovalModeChanged);
        return NoContent();
    }

    /// <summary>
    /// Gets the current refresh rate setting.
    /// </summary>
    /// <remarks>
    /// This is a public endpoint, needed for RefreshRateContext before authentication.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("refresh-rate")]
    [ProducesResponseType(typeof(RefreshRateResponse), StatusCodes.Status200OK)]
    public ActionResult<RefreshRateResponse> GetRefreshRate()
    {
        var rate = _stateService.GetRefreshRate();
        return Ok(new RefreshRateResponse { RefreshRate = rate });
    }

    /// <summary>
    /// Sets the refresh rate.
    /// </summary>
    /// <remarks>
    /// PATCH is the proper method here for configuration updates. Request body:
    /// { "refreshRate": "LIVE" | "ULTRA" | "REALTIME" | "STANDARD" | "RELAXED" | "SLOW", "saveId": "..." },
    /// where the optional saveId is copied into the push.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("refresh-rate")]
    [ProducesResponseType(typeof(RefreshRateResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RefreshRateResponse>> SetRefreshRateAsync([FromBody] SetRefreshRateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshRate))
        {
            return BadRequest(ApiResponse.Error("Refresh rate is required"));
        }

        var validRates = new[] { "LIVE", "ULTRA", "REALTIME", "STANDARD", "RELAXED", "SLOW" };
        if (!validRates.Contains(request.RefreshRate.ToUpperInvariant()))
        {
            return BadRequest(ApiResponse.Error("Invalid refresh rate. Must be LIVE, ULTRA, REALTIME, STANDARD, RELAXED, or SLOW"));
        }

        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            _stateService.SetRefreshRate(request.RefreshRate);
            _logger.LogInformation("Refresh rate set to: {Rate}", request.RefreshRate.ToUpperInvariant());

            // A user-role account follows the install-wide rate while its session has none of its own, and
            // the Users page draws it as that account's default.
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.SystemRefreshRateChanged, new
            {
                refreshRate = request.RefreshRate.ToUpperInvariant(),
                saveId = request.SaveId
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new RefreshRateResponse
        {
            Message = "Refresh rate updated",
            RefreshRate = request.RefreshRate.ToUpperInvariant()
        });
    }

    /// <summary>
    /// Gets the default refresh rate for guest users.
    /// </summary>
    /// <remarks>
    /// Anonymous access is intentional: the login screen displays the configured guest refresh rate
    /// before the user authenticates. Leaving this endpoint [Authorize] produced repeated 401
    /// challenges and log spam for every unauthenticated pageload.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("default-guest-refresh-rate")]
    [ProducesResponseType(typeof(DefaultGuestRefreshRateResponse), StatusCodes.Status200OK)]
    public ActionResult<DefaultGuestRefreshRateResponse> GetDefaultGuestRefreshRate()
    {
        var rate = _stateService.GetDefaultGuestRefreshRate();
        var locked = _stateService.GetGuestRefreshRateLocked();
        return Ok(new DefaultGuestRefreshRateResponse { RefreshRate = rate, Locked = locked });
    }

    /// <summary>
    /// Sets the default refresh rate for guest users.
    /// </summary>
    /// <remarks>
    /// PATCH is the proper method here for configuration updates. Request body:
    /// { "refreshRate": "LIVE" | "ULTRA" | "REALTIME" | "STANDARD" | "RELAXED" | "SLOW" }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("default-guest-refresh-rate")]
    [ProducesResponseType(typeof(RefreshRateResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RefreshRateResponse>> SetDefaultGuestRefreshRateAsync([FromBody] SetRefreshRateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshRate))
        {
            return BadRequest(ApiResponse.Error("Refresh rate is required"));
        }

        var normalizedRate = request.RefreshRate.Trim().ToUpperInvariant();
        var validRates = new[] { "LIVE", "ULTRA", "REALTIME", "STANDARD", "RELAXED", "SLOW" };
        if (!validRates.Contains(normalizedRate))
        {
            return BadRequest(ApiResponse.Error("Invalid refresh rate. Must be LIVE, ULTRA, REALTIME, STANDARD, RELAXED, or SLOW"));
        }

        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            _stateService.SetDefaultGuestRefreshRate(normalizedRate);
            _logger.LogInformation("Default guest refresh rate set to: {Rate}", normalizedRate);

            // Broadcast to all clients so guest users pick up the new default
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.DefaultGuestRefreshRateChanged, new
            {
                refreshRate = normalizedRate
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new RefreshRateResponse
        {
            Message = "Default guest refresh rate updated",
            RefreshRate = normalizedRate
        });
    }

    /// <summary>
    /// Locks or unlocks guest refresh rate selection.
    /// </summary>
    /// <remarks>
    /// Request body: { "locked": true | false }.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("guest-refresh-rate-lock")]
    [ProducesResponseType(typeof(GuestRefreshRateLockResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GuestRefreshRateLockResponse>> SetGuestRefreshRateLockAsync([FromBody] GuestRefreshRateLockRequest request)
    {
        if (request == null)
        {
            return BadRequest(ApiResponse.Error("Request body is required"));
        }

        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            _stateService.SetGuestRefreshRateLocked(request.Locked);
            _logger.LogInformation("Guest refresh rate lock set to: {Locked}", request.Locked);

            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.GuestRefreshRateLockChanged, new
            {
                locked = request.Locked
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new GuestRefreshRateLockResponse { Success = true, Locked = request.Locked });
    }

    /// <summary>
    /// Gets the default preferences a new guest session starts with, before any per-session override.
    /// </summary>
    [Authorize]
    [HttpGet("default-guest-preferences")]
    [ProducesResponseType(typeof(DefaultGuestPreferencesResponse), StatusCodes.Status200OK)]
    public ActionResult<DefaultGuestPreferencesResponse> GetDefaultGuestPreferences()
    {
        var state = _stateService.GetState();
        return Ok(new DefaultGuestPreferencesResponse
        {
            UseLocalTimezone = state.DefaultGuestUseLocalTimezone,
            UseUtcTimezone = state.DefaultGuestUseUtcTimezone,
            Use24HourFormat = state.DefaultGuestUse24HourFormat,
            SharpCorners = state.DefaultGuestSharpCorners,
            DisableTooltips = state.DefaultGuestDisableTooltips,
            ShowDatasourceLabels = state.DefaultGuestShowDatasourceLabels,
            ShowClientNicknames = state.DefaultGuestShowClientNicknames,
            AllowedTimeFormats = state.AllowedTimeFormats
        });
    }

    /// <summary>
    /// Sets which time formats guests are allowed to pick between, restricting the choices offered by
    /// the per-session clock preference.
    /// </summary>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("default-guest-preferences/allowed-time-formats")]
    [ProducesResponseType(typeof(AllowedTimeFormatsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AllowedTimeFormatsResponse>> SetAllowedTimeFormatsAsync([FromBody] SetAllowedTimeFormatsRequest request)
    {
        if (request.Formats == null || request.Formats.Count == 0)
        {
            return BadRequest(ApiResponse.Error("At least one time format must be allowed"));
        }

        // Validate all formats
        foreach (var format in request.Formats)
        {
            if (!TimeFormats.All.Contains(format))
            {
                return BadRequest(ApiResponse.Error($"Invalid time format: {format}. Valid formats are: {string.Join(", ", TimeFormats.All)}"));
            }
        }

        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            _stateService.UpdateState(state =>
            {
                state.AllowedTimeFormats = request.Formats.Distinct().ToList();
            });

            _logger.LogInformation("Allowed time formats set to: {Formats}", string.Join(", ", request.Formats));

            // Broadcast to all clients
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.AllowedTimeFormatsChanged, new
            {
                formats = request.Formats
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new AllowedTimeFormatsResponse { Message = "Allowed time formats updated", Formats = request.Formats });
    }

    /// <summary>
    /// Writes the three default-guest clock fields in one update.
    /// </summary>
    /// <remarks>
    /// Sent as separate requests they cross each other: a guest session created between two of them
    /// copies a clock nobody chose, a second admin changing the clock at the same time leaves the
    /// three fields describing no option at all, and a listener that sees only the field that moved
    /// cannot tell whether the guest it is holding still follows the default. The clock the admin
    /// replaced travels with the new one so it can.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("default-guest-preferences/clock")]
    [ProducesResponseType(typeof(DefaultGuestClockResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetDefaultGuestClockAsync([FromBody] UserPreferencesService.ClockPreferences clock)
    {
        if (clock == null)
        {
            return BadRequest(ApiResponse.Error("A default guest clock needs a value"));
        }

        // Settles the three against each other before anything is stored, so the tuple a new guest copies
        // and the tuple the listeners compare against are the one an admin could have picked.
        UserPreferencesService.NormalizeClockPreferences(clock);

        var previousClock = new UserPreferencesService.ClockPreferences();
        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            _stateService.UpdateState(state =>
            {
                previousClock.UseUtcTimezone = state.DefaultGuestUseUtcTimezone;
                previousClock.UseLocalTimezone = state.DefaultGuestUseLocalTimezone;
                previousClock.Use24HourFormat = state.DefaultGuestUse24HourFormat;

                state.DefaultGuestUseUtcTimezone = clock.UseUtcTimezone;
                state.DefaultGuestUseLocalTimezone = clock.UseLocalTimezone;
                state.DefaultGuestUse24HourFormat = clock.Use24HourFormat;
            });

            _logger.LogInformation(
                "Default guest clock set to utc={UseUtc}, local={UseLocal}, 24h={Use24Hour}",
                clock.UseUtcTimezone, clock.UseLocalTimezone, clock.Use24HourFormat);

            // Broadcast to all clients so other admins and guest users can update
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.DefaultGuestPreferencesChanged, new
            {
                key = DefaultGuestClockKey,
                clock,
                previousClock
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new DefaultGuestClockResponse { Message = "Default guest clock updated", Clock = clock });
    }

    /// <summary>
    /// Sets a single default guest preference by key.
    /// </summary>
    /// <remarks>
    /// The three clock fields are handled separately by <see cref="SetDefaultGuestClockAsync"/>
    /// since they must be written together.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("default-guest-preferences/{key}")]
    [ProducesResponseType(typeof(DefaultGuestPreferenceResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetDefaultGuestPreferenceAsync(
        string key,
        [FromBody] SetBoolPreferenceRequest request,
        [FromServices] IDashboardBatchService dashboardBatchService)
    {
        // The three clock fields are deliberately absent: between them they hold one choice, and this
        // route can only ever carry one of them, so accepting them here is what let a half-applied clock
        // become visible and durable. They go through the clock route above.
        var validKeys = new[] { "sharpCorners", "disableTooltips", "showDatasourceLabels", "showClientNicknames" };
        if (!validKeys.Contains(key))
        {
            return BadRequest(ApiResponse.Error($"Invalid preference key: {key}"));
        }

        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            var nicknamesChanged = false;
            bool previousValue = false;
            _stateService.UpdateState(state =>
            {
                switch (key)
                {
                    case "sharpCorners":
                        previousValue = state.DefaultGuestSharpCorners;
                        state.DefaultGuestSharpCorners = request.Value;
                        break;
                    case "disableTooltips":
                        previousValue = state.DefaultGuestDisableTooltips;
                        state.DefaultGuestDisableTooltips = request.Value;
                        break;
                    case "showDatasourceLabels":
                        previousValue = state.DefaultGuestShowDatasourceLabels;
                        state.DefaultGuestShowDatasourceLabels = request.Value;
                        break;
                    case "showClientNicknames":
                        previousValue = state.DefaultGuestShowClientNicknames;
                        nicknamesChanged = previousValue != request.Value;
                        state.DefaultGuestShowClientNicknames = request.Value;
                        break;
                }
            });

            // The cached Dashboard batches carry the client names guests see, so they are rebuilt with the new switch.
            if (nicknamesChanged)
            {
                dashboardBatchService.InvalidateLiveCache();
            }

            _logger.LogInformation("Default guest preference {Key} set to: {Value}", key, request.Value);

            // Broadcast to all clients so other admins and guest users can update
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.DefaultGuestPreferencesChanged, new
            {
                key,
                value = request.Value,
                previousValue
            }));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new DefaultGuestPreferenceResponse { Message = $"Default guest preference {key} updated", Key = key, Value = request.Value });
    }

    /// <summary>
    /// Gets the default prefill panel settings.
    /// </summary>
    /// <remarks>
    /// Session-aware: a guest session's thread limit for the requested service clamps the returned max
    /// concurrency, while an admin session gets no clamp. Without <paramref name="service"/> the Steam
    /// limit applies; a value that is not a service id answers 400.
    /// </remarks>
    [Authorize]
    [HttpGet("prefill-defaults")]
    [ProducesResponseType(typeof(PrefillDefaultsResponse), StatusCodes.Status200OK)]
    public ActionResult<PrefillDefaultsResponse> GetPrefillDefaults([FromQuery] string? service)
    {
        var platform = service == null ? PrefillPlatform.Steam : service.ToPrefillPlatform();
        if (platform == null)
        {
            return BadRequest(ApiResponse.Invalid($"Unknown prefill service: {service}"));
        }

        // A per-user guest limit is stored as the admin sent it, so it can read above the daemon ceiling, and
        // every daemon refuses more than the ceiling, so the ceiling caps it for every caller.
        var maxThreadLimit = GetSession() is { } session
            && GuestThreadLimit.Resolve(platform.Value, session, _userPreferencesService, _stateService) is int guestLimit
            ? Math.Min(guestLimit, DaemonStatus.RequestCeiling)
            : (int?)null;
        var requestLimit = maxThreadLimit ?? DaemonStatus.RequestCeiling;
        var maxConcurrency = ClampConcurrency(
            _stateService.GetDefaultPrefillMaxConcurrency(), requestLimit);

        return Ok(new PrefillDefaultsResponse
        {
            OperatingSystems = _stateService.GetDefaultPrefillOperatingSystems(),
            MaxConcurrency = maxConcurrency,
            MaxThreadLimit = maxThreadLimit,
            AutoMaxConcurrency = requestLimit,
            Mode = _stateService.GetDefaultPrefillMode(),
            Languages = _stateService.GetDefaultPrefillLanguages()
        });
    }

    /// <summary>
    /// Updates the default prefill panel settings.
    /// </summary>
    /// <remarks>
    /// Broadcasts the change so open prefill panels pick up the new defaults without a reload.
    /// </remarks>
    [Authorize(Policy = "AccountHolder")]
    [HttpPatch("prefill-defaults")]
    [ProducesResponseType(typeof(PrefillDefaultsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PrefillDefaultsResponse>> SetPrefillDefaultsAsync([FromBody] SetPrefillDefaultsRequest request)
    {
        // Checked before any write, so a refused request changes nothing.
        PrefillDownloadMode.RefuseUnknown(request.Mode);
        RiotLanguages.RefuseUnknown(request.Languages);

        int? steamMaxThreadLimit;
        await _defaultGuestPreferencesWriteLock.WaitAsync();
        try
        {
            if (request.OperatingSystems != null)
            {
                _stateService.SetDefaultPrefillOperatingSystems(request.OperatingSystems);
            }
            if (request.MaxConcurrency != null)
            {
                _stateService.SetDefaultPrefillMaxConcurrency(request.MaxConcurrency);
            }
            if (request.Mode != null)
            {
                _stateService.SetDefaultPrefillMode(request.Mode);
            }
            if (request.Languages != null)
            {
                _stateService.SetDefaultPrefillLanguages(request.Languages);
            }

            steamMaxThreadLimit = GetSession() is { } session
                ? GuestThreadLimit.Resolve(PrefillPlatform.Steam, session, _userPreferencesService, _stateService)
                : null;

            // Read under the lock: the push leaves later, when another save may already have stored newer defaults.
            var stored = new
            {
                operatingSystems = _stateService.GetDefaultPrefillOperatingSystems(),
                maxConcurrency = _stateService.GetDefaultPrefillMaxConcurrency(),
                maxThreadLimit = steamMaxThreadLimit,
                mode = _stateService.GetDefaultPrefillMode(),
                languages = _stateService.GetDefaultPrefillLanguages()
            };
            PushOrder.Send(() => _notifications.NotifyAllAsync(SignalREvents.PrefillDefaultsChanged, stored));
        }
        finally
        {
            _defaultGuestPreferencesWriteLock.Release();
        }

        return Ok(new PrefillDefaultsResponse
        {
            OperatingSystems = _stateService.GetDefaultPrefillOperatingSystems(),
            MaxConcurrency = _stateService.GetDefaultPrefillMaxConcurrency(),
            MaxThreadLimit = steamMaxThreadLimit,
            AutoMaxConcurrency = steamMaxThreadLimit ?? DaemonStatus.RequestCeiling,
            Mode = _stateService.GetDefaultPrefillMode(),
            Languages = _stateService.GetDefaultPrefillLanguages()
        });
    }

    private UserSession? GetSession() => HttpContext.GetUserSession();

    /// <summary>
    /// Clamp the default concurrency value so it does not exceed the guest thread limit.
    /// "auto" passes through unchanged; numeric values are capped.
    /// </summary>
    private static string ClampConcurrency(string concurrency, int? maxThreadLimit)
    {
        if (!maxThreadLimit.HasValue) return concurrency;

        var limit = maxThreadLimit.Value;

        if (int.TryParse(concurrency, out var numeric) && numeric > limit)
            return limit.ToString();

        return concurrency;
    }

    /// <summary>
    /// Merges an incoming completed-platforms JSON object with the stored one so a stale save cannot
    /// drop a platform another window already marked finished. Explicit null is handled by the caller
    /// to clear the entire value.
    /// </summary>
    private static string MergeCompletedPlatforms(string? stored, string incoming)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return incoming;
        }

        try
        {
            using JsonDocument storedDoc = JsonDocument.Parse(stored);
            if (storedDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return incoming;
            }

            JsonDocument incomingDoc;
            try
            {
                incomingDoc = JsonDocument.Parse(incoming);
            }
            catch (JsonException)
            {
                return stored;
            }

            using (incomingDoc)
            {
                if (incomingDoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return stored;
                }

                JsonElement storedRoot = storedDoc.RootElement;
                JsonElement incomingRoot = incomingDoc.RootElement;
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    foreach (JsonProperty property in storedRoot.EnumerateObject())
                    {
                        if (incomingRoot.TryGetProperty(property.Name, out JsonElement incomingValue))
                        {
                            bool keepStored =
                                (incomingValue.ValueKind == JsonValueKind.Null && property.Value.ValueKind != JsonValueKind.Null)
                                || (incomingValue.ValueKind == JsonValueKind.False && property.Value.ValueKind == JsonValueKind.True);
                            writer.WritePropertyName(property.Name);
                            (keepStored ? property.Value : incomingValue).WriteTo(writer);
                        }
                        else
                        {
                            property.WriteTo(writer);
                        }
                    }

                    foreach (JsonProperty property in incomingRoot.EnumerateObject())
                    {
                        if (!storedRoot.TryGetProperty(property.Name, out _))
                        {
                            property.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }

                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
        catch (JsonException)
        {
            return incoming;
        }
    }

}
