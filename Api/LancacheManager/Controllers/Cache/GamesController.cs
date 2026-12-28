// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Models;
using LancacheManager.Core;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Hubs;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.AspNetCore.Mvc;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;
using static LancacheManager.Controllers.CacheRouteGuards;
using Microsoft.AspNetCore.Authorization;

namespace LancacheManager.Controllers;

/// <summary>
/// RESTful controller for game cache detection and management
/// Handles game detection operations and game-specific cache removal
/// </summary>
[ApiController]
[Route("api/games")]
[Authorize(Policy = "AccountHolder")]
public class GamesController : ControllerBase
{
    private readonly GameCacheDetectionService _gameCacheDetectionService;
    private readonly GameDetectionService _gameDetectionService;
    private readonly CacheManagementService _cacheManagementService;
    private readonly ISignalRNotificationService _notifications;
    private readonly ILogger<GamesController> _logger;
    private readonly IPathResolver _pathResolver;
    private readonly IUnifiedOperationTracker _operationTracker;
    private readonly IOperationWaitlist _operationQueue;
    private readonly DatasourceCapabilityService _capabilityService;
    private readonly CacheScanGate _cacheScanGate;
    private readonly IServiceProvider _services;

    public GamesController(
        GameCacheDetectionService gameCacheDetectionService,
        GameDetectionService gameDetectionService,
        CacheManagementService cacheManagementService,
        ISignalRNotificationService notifications,
        ILogger<GamesController> logger,
        IPathResolver pathResolver,
        IUnifiedOperationTracker operationTracker,
        IOperationWaitlist operationQueue,
        DatasourceCapabilityService capabilityService,
        CacheScanGate cacheScanGate,
        IServiceProvider services)
    {
        _services = services;
        _capabilityService = capabilityService;
        _cacheScanGate = cacheScanGate;
        _gameCacheDetectionService = gameCacheDetectionService;
        _gameDetectionService = gameDetectionService;
        _cacheManagementService = cacheManagementService;
        _notifications = notifications;
        _logger = logger;
        _pathResolver = pathResolver;
        _operationTracker = operationTracker;
        _operationQueue = operationQueue;
    }

    /// <summary>
    /// Removes a game from the cache.
    /// </summary>
    /// <remarks>
    /// DELETE is the proper method for removing resources. Deletes every cached file the game
    /// owns, so the caller must declare <see cref="CacheRemovalScope.CacheFiles"/>.
    /// </remarks>
    /// <param name="scope">Must be <see cref="CacheRemovalScope.CacheFiles"/>; any other value is refused.</param>
    [HttpDelete("{appId}")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(GameRemovalStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveGameFromCacheAsync(long appId, [FromQuery] string? scope = null)
    {
        var scopeError = EnsureCacheFileScopeDeclared(_logger, scope, $"[RemoveGameFromCache] AppId {appId}:");
        if (scopeError != null)
        {
            return scopeError;
        }

        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // CRITICAL: Check write permissions BEFORE starting the operation
        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove game from cache", $"[RemoveGameFromCache] AppId {appId}:", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        _logger.LogInformation("Starting background game removal for AppId: {AppId}", appId);

        // Get game name for tracking
        GameCacheDetectionService.DetectionOperationResponse? cachedResults = await _gameCacheDetectionService.GetCachedDetectionAsync();
        var gameName = cachedResults?.Games?.FirstOrDefault(g => g.SteamAppId == appId)?.GameName ?? $"Game {appId}";

        var prefillDaemon = ResolvePrefillDaemon(PrefillPlatform.Steam);

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; one that conflicts with another operation, or that arrives while a
        // prefill run of its platform runs, is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.GameRemoval, ConflictScope.SteamGame(appId), $"Game Removal ({gameName})",
            () => StartGameRemovalAsync(
                prefillDaemon,
                ConflictScope.SteamGame(appId),
                targetKey: appId.ToString(),
                displayName: gameName,
                operationLabel: $"Game Removal: {gameName}",
                appId: appId,
                removalKind: "steam",
                epicAppId: null,
                service: null,
                gameKey: null),
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: gameName);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new GameRemovalStartResponse
        {
            Message = $"Started removal of game {appId} from cache",
            OperationId = queueResponse.OperationId,
            AppId = appId.ToString(),
            GameName = gameName,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Removes an Epic game from the cache by its Epic app id.
    /// </summary>
    /// <remarks>
    /// Uses the Rust cache_epic_remove binary to delete the cache files of the game's Epic app id,
    /// then its log entries and database records, the same three-step process as Steam game
    /// removal, so the caller must declare <see cref="CacheRemovalScope.CacheFiles"/>. The name in
    /// the route is the operation's display text only.
    /// </remarks>
    /// <param name="scope">Must be <see cref="CacheRemovalScope.CacheFiles"/>; any other value is refused.</param>
    /// <param name="epicAppId">The game's Epic app id; required, because two Epic games can share a title.</param>
    [HttpDelete("epic/{gameName}")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(GameRemovalStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveEpicGameFromCacheAsync(string gameName, [FromQuery] string? scope = null, [FromQuery] string? epicAppId = null)
    {
        var scopeError = EnsureCacheFileScopeDeclared(_logger, scope, $"[RemoveEpicGame] '{gameName}':");
        if (scopeError != null)
        {
            return scopeError;
        }

        if (string.IsNullOrWhiteSpace(epicAppId))
        {
            return BadRequest(ApiResponse.Error("Query parameter 'epicAppId' is required and must not be empty."));
        }

        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // Check write permissions before starting
        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove Epic game from cache", $"[RemoveEpicGame] '{gameName}':", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        _logger.LogInformation("Starting background Epic game removal for: {GameName}", gameName);

        var prefillDaemon = ResolvePrefillDaemon(PrefillPlatform.Epic);

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; one that conflicts with another operation, or that arrives while a
        // prefill run of its platform runs, is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.GameRemoval, ConflictScope.EpicGame(epicAppId),
            $"Epic Game Removal ({gameName})",
            () => StartGameRemovalAsync(
                prefillDaemon,
                ConflictScope.EpicGame(epicAppId),
                targetKey: epicAppId,
                displayName: gameName,
                operationLabel: $"Epic Game Removal: {gameName}",
                appId: null,
                removalKind: "epic",
                epicAppId: epicAppId,
                service: "epicgames",
                gameKey: null),
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: gameName);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new GameRemovalStartResponse
        {
            Message = $"Started removal of Epic game {gameName} from cache",
            OperationId = queueResponse.OperationId,
            AppId = string.Empty,
            GameName = gameName,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Removes a named game (Blizzard, Riot, Xbox) from the cache.
    /// </summary>
    /// <remarks>
    /// These games have no Steam AppId and no Epic AppId; their identity is the game's key (product
    /// code, patchline or product id) within its service.
    /// Dispatches to the per-service Rust binary (cache_{service}_remove) to delete cache files,
    /// log entries, and database records, the same three-step process as Epic game removal, so the
    /// caller must declare <see cref="CacheRemovalScope.CacheFiles"/>.
    /// </remarks>
    /// <param name="scope">Must be <see cref="CacheRemovalScope.CacheFiles"/>; any other value is refused.</param>
    /// <param name="gameKey">The detection row's key; required, because two editions can share a title.</param>
    [HttpDelete("named/{service}/{gameName}")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(GameRemovalStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RemoveNamedGameFromCacheAsync(string service, string gameName, [FromQuery] string? scope = null, [FromQuery] string? gameKey = null)
    {
        var scopeError = EnsureCacheFileScopeDeclared(_logger, scope, $"[RemoveNamedGame] '{service}' / '{gameName}':");
        if (scopeError != null)
        {
            return scopeError;
        }

        if (string.IsNullOrWhiteSpace(gameKey))
        {
            return BadRequest(ApiResponse.Error("Query parameter 'gameKey' is required and must not be empty."));
        }

        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // Check write permissions before starting
        var permissionError = await EnsureDirectoriesWritable(
            _pathResolver, _logger, "remove game from cache", $"[RemoveNamedGame] '{service}' / '{gameName}':", CancellationToken.None);
        if (permissionError != null)
        {
            return permissionError;
        }

        _logger.LogInformation("Starting background named game removal for: '{Service}' / '{GameName}'", service, gameName);

        // One scope for the run and its queue entry: two editions sharing a title never wait on each other.
        var conflictScope = ConflictScope.NamedGame(service, gameKey);

        var prefillDaemon = ResolvePrefillDaemon(service.ToPrefillPlatform());

        // Wait-queue model: the queue checks and starts under one lock, so two requests sent
        // together cannot both start; one that conflicts with another operation, or that arrives while a
        // prefill run of its platform runs, is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.GameRemoval, conflictScope,
            $"Game Removal ({gameName})",
            () => StartGameRemovalAsync(
                prefillDaemon,
                conflictScope,
                targetKey: conflictScope.Key,
                displayName: gameName,
                operationLabel: $"Game Removal: {gameName}",
                appId: null,
                removalKind: "named",
                epicAppId: null,
                service: service,
                gameKey: gameKey),
            OperationRequestKey.Plain, reportRefusal: false, notice: null, target: gameName);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        return Accepted(new GameRemovalStartResponse
        {
            Message = $"Started removal of game {gameName} from cache",
            OperationId = queueResponse.OperationId,
            AppId = string.Empty,
            GameName = gameName,
            Status = OperationStatus.Running
        });
    }

    // Read at request time: the request's services are gone when the wait-queue starts a parked removal, and the
    // daemon is a singleton that outlives them. A service with no prefill platform has no daemon to wait for.
    private PrefillDaemonServiceBase? ResolvePrefillDaemon(PrefillPlatform? platform)
        => platform is { } prefillPlatform ? PrefillDaemonServiceBase.ResolveDaemon(_services, prefillPlatform) : null;

    // Shared start path so the wait-queue can run it verbatim at promotion time without capturing
    // the HTTP request's cancellation token in the removal lambdas.
    private async Task<Guid?> StartGameRemovalAsync(
        PrefillDaemonServiceBase? prefillDaemon,
        ConflictScope conflictScope,
        string targetKey,
        string displayName,
        string operationLabel,
        long? appId,
        string removalKind,
        string? epicAppId,
        string? service,
        string? gameKey)
    {
        prefillDaemon?.BlockWhileRunning(conflictScope);

        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>, Task<CacheManagementService.GameCacheRemovalReport>> removeFunc;
        Func<CancellationToken, Task> preflightAsync;
        Func<long, Task>? onSuccess = null;

        switch (removalKind)
        {
            case "steam":
                removeFunc = (Guid opId, CancellationToken cancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task> onProgress) =>
                    _cacheManagementService.RemoveGameFromCacheAsync(appId!.Value, onProgress, opId, cancellationToken);
                preflightAsync = cancellationToken => _cacheManagementService.PreflightGameRemovalAsync(appId!.Value, cancellationToken);
                onSuccess = async (long _) => await _gameCacheDetectionService.RemoveGameFromCacheAsync(appId!.Value);
                break;
            case "epic":
                removeFunc = (Guid opId, CancellationToken cancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task> onProgress) =>
                    _cacheManagementService.RemoveEpicGameFromCacheAsync(displayName, epicAppId!, onProgress, opId, cancellationToken);
                preflightAsync = cancellationToken => _cacheManagementService.PreflightEpicGameRemovalAsync(displayName, epicAppId!, cancellationToken);
                break;
            case "named":
                removeFunc = (Guid opId, CancellationToken cancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task> onProgress) =>
                    _cacheManagementService.RemoveNamedGameFromCacheAsync(service!, displayName, gameKey!, onProgress, opId, cancellationToken);
                preflightAsync = cancellationToken => _cacheManagementService.PreflightNamedGameRemovalAsync(service!, displayName, gameKey!, cancellationToken);
                break;
            default:
                throw new InvalidOperationException($"Unsupported game removal kind '{removalKind}'");
        }

        return await StartRemovalAsync(
            targetKey,
            displayName,
            operationLabel,
            appId,
            removalKind,
            epicAppId,
            service,
            gameKey,
            removeFunc,
            preflightAsync,
            onSuccess);
    }

    /// <summary>
    /// Shared background removal wrapper for Steam, Epic, and named (Blizzard/Riot) game removal.
    /// Handles: tracker registration, Started event, Task.Run with progress/complete/error/cancel.
    /// </summary>
    /// <param name="entityKey">Tracker entity key (e.g., "123" for Steam, "epic-GameName" for Epic)</param>
    /// <param name="displayName">Game display name for notifications</param>
    /// <param name="operationLabel">Operation label for the tracker (e.g., "Game Removal: Halo")</param>
    /// <param name="appId">Steam AppId (0 for Epic games)</param>
    /// <param name="service">Cache service the game belongs to (the named route's service, "epicgames" for Epic); null for Steam</param>
    /// <param name="gameKey">Typed key of a named game (product code, patchline or product id); null for Steam and Epic</param>
    /// <param name="removeFunc">The actual removal function that accepts cancellation token and progress callback</param>
    /// <param name="onSuccess">Optional callback after successful removal (e.g., Steam removes from detection cache)</param>
    private async Task<Guid> StartRemovalAsync(
        string entityKey,
        string displayName,
        string operationLabel,
        long? appId,
        string entityKind,
        string? epicAppId,
        string? service,
        string? gameKey,
        Func<Guid, CancellationToken, Func<double, string, Dictionary<string, object?>?, int, long, Task>, Task<CacheManagementService.GameCacheRemovalReport>> removeFunc,
        Func<CancellationToken, Task> preflightAsync,
        Func<long, Task>? onSuccess)
    {
        var isEpic = entityKind == "epic";
        // Both Epic and named games are keyed by their own store id: their payloads carry SteamAppId=null
        // (Steam is the only appId-keyed kind).
        var isKeyed = entityKind != "steam";
        // Named (Blizzard/Riot/Xbox) are keyed and not Epic — use appId-free stage keys.
        var isNamed = isKeyed && !isEpic;
        var startingStageKey = isEpic ? "signalr.epicRemove.starting" : (isNamed ? "signalr.namedRemove.starting" : "signalr.gameRemove.starting");
        var completeStageKey = isEpic ? "signalr.epicRemove.complete" : (isNamed ? "signalr.namedRemove.complete" : "signalr.gameRemove.complete");
        var canceledStageKey = isEpic ? "signalr.epicRemove.canceled" : "signalr.gameRemove.canceled";
        var errorStageKey = isEpic ? "signalr.epicRemove.error.fatal" : "signalr.gameRemove.error.fatal";

        // Register with unified operation tracker for centralized cancellation and tracking.
        // EntityKind + EpicAppId let the REST recovery endpoint /api/cache/removals/active
        // project scope-aware identity onto GameRemovalInfo.
        var removalMetrics = new RemovalMetrics
        {
            EntityKey = entityKey,
            EntityName = displayName,
            EntityKind = entityKind,
            EpicAppId = epicAppId,
            Service = service,
            GameKey = gameKey
        };
        var repairTarget = entityKind switch
        {
            "steam" => new CacheRepairTarget
            {
                SteamAppId = checked((uint)appId!.Value)
            },
            "epic" => new CacheRepairTarget
            {
                EpicGame = displayName,
                GameKey = epicAppId
            },
            "named" => new CacheRepairTarget
            {
                GameName = displayName,
                Service = service,
                GameKey = gameKey
            },
            _ => throw new InvalidOperationException(
                $"Unsupported game removal kind '{entityKind}'")
        };
        var operationId = await TrackedRemovalOperationRunner.StartAsync(
            _operationTracker,
            _notifications,
            new RemovalOperationConfig<CacheManagementService.GameCacheRemovalReport>(
                OperationType: OperationType.GameRemoval,
                OperationLabel: operationLabel,
                Target: displayName,
                Metrics: removalMetrics,
                StartedEventName: SignalREvents.GameRemovalStarted,
                BuildStarted: id => new GameRemovalStarted(
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    GameName: displayName,
                    StageKey: startingStageKey,
                    Timestamp: DateTime.UtcNow,
                    Context: CacheManagementService.RemovalContext(displayName, appId, epicAppId),
                    Service: service,
                    GameKey: gameKey),
                ProgressEventName: SignalREvents.GameRemovalProgress,
                InitialStageKey: startingStageKey,
                BuildInitialProgress: id => new GameRemovalProgress(
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    GameName: displayName,
                    StageKey: startingStageKey,
                    Context: CacheManagementService.RemovalContext(displayName, appId, epicAppId),
                    Service: service,
                    GameKey: gameKey),
                BuildProgress: (id, update) => new GameRemovalProgress(
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    GameName: displayName,
                    StageKey: update.StageKey,
                    PercentComplete: update.PercentComplete,
                    FilesDeleted: update.FilesDeleted,
                    BytesFreed: update.BytesFreed,
                    Context: update.Context,
                    Service: service,
                    GameKey: gameKey),
                CompleteEventName: SignalREvents.GameRemovalComplete,
                FinalizingStageKey: "signalr.gameRemove.finalizing",
                BuildFinalizingProgress: (id, report) => new GameRemovalProgress(
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    GameName: displayName,
                    StageKey: "signalr.gameRemove.finalizing",
                    PercentComplete: 100.0,
                    FilesDeleted: report.CacheFilesDeleted,
                    BytesFreed: (long)report.TotalBytesFreed,
                    Context: CacheManagementService.RemovalContext(
                        displayName,
                        appId,
                        epicAppId,
                        filesDeleted: report.CacheFilesDeleted,
                        bytesFreed: (long)report.TotalBytesFreed,
                        logEntriesRemoved: report.LogEntriesRemoved),
                    Service: service,
                    GameKey: gameKey),
                BuildSuccess: (id, report) => new GameRemovalComplete(
                    Success: true,
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    StageKey: completeStageKey,
                    GameName: displayName,
                    FilesDeleted: report.CacheFilesDeleted,
                    BytesFreed: (long)report.TotalBytesFreed,
                    LogEntriesRemoved: report.LogEntriesRemoved,
                    Context: CacheManagementService.RemovalContext(
                        displayName,
                        appId,
                        epicAppId,
                        filesDeleted: report.CacheFilesDeleted,
                        bytesFreed: (long)report.TotalBytesFreed,
                        logEntriesRemoved: report.LogEntriesRemoved),
                    EntityKept: report.EntityKept),
                BuildCanceled: id => new GameRemovalComplete(
                    Success: false,
                    OperationId: id,
                    SteamAppId: isKeyed ? null : appId,
                    EpicAppId: isEpic ? epicAppId : null,
                    StageKey: canceledStageKey,
                    GameName: displayName,
                    Context: CacheManagementService.RemovalContext(displayName, appId, epicAppId),
                    // Without this the card reads as a failure: success:false alone is
                    // indistinguishable from a genuine error, so the UI paints it red and
                    // announces it as an alert. A run the user stopped is not a fault.
                    Canceled: true),
                BuildErrorProgress: (id, ex) =>
                {
                    RunWarning? refusal = ScheduledServiceBase.RefusalReason(ex);
                    return new GameRemovalProgress(
                        OperationId: id,
                        SteamAppId: isKeyed ? null : appId,
                        EpicAppId: isEpic ? epicAppId : null,
                        GameName: displayName,
                        // A refusal names its reason by key, so the card shows that reason in the reader's language.
                        StageKey: refusal is not null ? refusal.StageKey : errorStageKey,
                        PercentComplete: 0.0,
                        Context: CacheManagementService.WithFailureValues(
                            CacheManagementService.RemovalContext(displayName, appId, epicAppId, errorDetail: ex.Message),
                            refusal?.Context),
                        Service: service,
                        GameKey: gameKey);
                },
                BuildErrorComplete: (id, ex) =>
                {
                    RunWarning? refusal = ScheduledServiceBase.RefusalReason(ex);
                    return new GameRemovalComplete(
                        Success: false,
                        OperationId: id,
                        SteamAppId: isKeyed ? null : appId,
                        EpicAppId: isEpic ? epicAppId : null,
                        StageKey: refusal is not null ? refusal.StageKey : errorStageKey,
                        GameName: displayName,
                        Context: CacheManagementService.WithFailureValues(
                            CacheManagementService.RemovalContext(displayName, appId, epicAppId, errorDetail: ex.Message),
                            refusal?.Context),
                        // The browser shows an error ahead of the stage key, so none is sent: the error key's sentence
                        // names the server log, and the text goes along as errorDetail.
                        Error: null);
                },
                ExecuteAsync: (opId, cancellationToken, onProgress) => removeFunc(
                    opId,
                    cancellationToken,
                    (percentComplete, stageKey, context, filesDeleted, bytesFreed) =>
                        onProgress(new RemovalProgressUpdate(
                            percentComplete,
                            stageKey,
                            context,
                            filesDeleted,
                            bytesFreed))),
                BuildRepair: id => _cacheManagementService.BuildRemovalRepair(
                    id,
                    OperationType.GameRemoval,
                    operationLabel,
                    removalMetrics,
                    repairTarget),
                PrepareRepairAsync: async (repair, cancellationToken) =>
                {
                    await preflightAsync(cancellationToken);
                    await _cacheManagementService.PrepareRepairAsync(repair, cancellationToken);
                },
                FinishRepairAsync: _cacheManagementService.FinishRemovalRepairAsync,
                ApplyProgressMetrics: (metrics, update) =>
                {
                    metrics.FilesDeleted = update.FilesDeleted;
                    metrics.BytesFreed = update.BytesFreed;
                },
                ApplyFinalMetrics: (metrics, report) =>
                {
                    metrics.FilesDeleted = report.CacheFilesDeleted;
                    metrics.BytesFreed = (long)report.TotalBytesFreed;
                },
                OnSuccessAsync: async report =>
                {
                    // A run that left files on a failed datasource keeps the game listed, so its detection row stays.
                    if (onSuccess != null && appId.HasValue && !report.EntityKept)
                    {
                        await onSuccess(appId.Value);
                    }
                },
                LogSuccess: (_, report) =>
                {
                    _logger.LogInformation(
                        "Game removal completed for {EntityKey} ({DisplayName}) - Deleted {Files} files, freed {Bytes} bytes",
                        entityKey,
                        displayName,
                        report.CacheFilesDeleted,
                        report.TotalBytesFreed);
                },
                LogCanceled: _ =>
                {
                    _logger.LogInformation("Game removal canceled for {EntityKey}", entityKey);
                },
                LogFailure: (_, ex) =>
                {
                    _logger.LogError(ex, "Error during game removal for {EntityKey}", entityKey);
                }));

        return operationId;
    }

    /// <summary>
    /// Starts game detection in the cache.
    /// </summary>
    /// <remarks>
    /// POST is acceptable since this starts an asynchronous operation.
    /// </remarks>
    /// <param name="forceRefresh">
    /// When true, runs a full scan of every cache entry. When false (default), runs a quick
    /// incremental scan that only looks at what changed since the last detection.
    /// </param>
    [HttpPost("detect")]
    [ProducesResponseType(typeof(OperationStartResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(GameDetectionStartResponse), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> DetectGamesAsync([FromQuery] bool forceRefresh = false)
    {
        var capabilityError = await DenyIfKeyDependentUnavailable(_capabilityService, CancellationToken.None);
        if (capabilityError != null)
        {
            return capabilityError;
        }

        // Asked before the conflict check below, because that check parks a conflicting request
        // and answers 202. A person waiting on this response needs the refusal now, not a waiting
        // card that fails later.
        var downloadDenial = _cacheScanGate.CheckDownloadInProgress();
        if (downloadDenial != null)
        {
            // Coded, unlike the capability denial above: same status, same shape, and only the
            // body says whether this is "try again later" or something the operator must fix.
            return BadRequest(ApiResponse.DownloadInProgress(downloadDenial));
        }

        // forceRefresh=true means full scan (incremental=false)
        // forceRefresh=false means quick scan (incremental=true)
        var incremental = !forceRefresh;

        // A full scan never joins an incremental one; the queue tells them apart by this mode. The notice
        // carries it too, so a scan a download turns away at promotion is held and run as this same type.
        var scanType = incremental ? DetectionScanType.Incremental : DetectionScanType.Full;

        // A scan started from this page follows the game detection schedule's notification mode.
        var notice = new RunNotice(_gameDetectionService.EffectiveNotificationMode, RunTrigger.Manual)
        {
            RequestedScanType = scanType
        };

        // StartDetectionAsync returns null only for the already-running race; capability
        // refusals remain failures so queue promotion cannot misclassify them as an active scan.
        Task<Guid?> StartDetectionCoreAsync() =>
            _gameCacheDetectionService.StartDetectionAsync(notice, incremental);

        // The queue checks and starts under one lock, so a clear and a detection sent at the same
        // moment cannot both start; a conflicting detection is parked (visible waiting card), never 409'd.
        var queueResponse = await _operationQueue.EnqueueAsync(
            OperationType.GameDetection, ConflictScope.Bulk(), "Game Detection",
            StartDetectionCoreAsync, new GameDetectionRequestKey(scanType), reportRefusal: false, notice: notice, target: null);
        if (queueResponse.Status is OperationStartStatus.Queued or OperationStartStatus.AlreadyRunning)
        {
            return Accepted(queueResponse);
        }

        _logger.LogInformation("Started game detection operation: {OperationId} (forceRefresh={ForceRefresh}, incremental={Incremental})", queueResponse.OperationId, forceRefresh, incremental);

        return Accepted(new GameDetectionStartResponse
        {
            Message = forceRefresh ? "Full scan started" : "Incremental scan started",
            OperationId = queueResponse.OperationId,
            Status = OperationStatus.Running
        });
    }

    /// <summary>
    /// Gets the currently running detection operation.
    /// </summary>
    [HttpGet("detect/active")]
    [ProducesResponseType(typeof(ActiveDetectionResponse), StatusCodes.Status200OK)]
    public ActionResult<ActiveDetectionResponse> GetActiveDetection()
    {
        var activeOperation = _gameCacheDetectionService.GetActiveOperation();

        if (activeOperation == null)
        {
            return Ok(new ActiveDetectionResponse { IsProcessing = false, Operation = null });
        }

        return Ok(new ActiveDetectionResponse
        {
            IsProcessing = true,
            Operation = activeOperation
        });
    }

    /// <summary>
    /// Gets cached game detection results.
    /// </summary>
    /// <remarks>
    /// Returns the full (non-slim) shape, including the sample URLs, depot ids and datasource
    /// names the dashboard's slim variant omits to keep its payload small. Used by the admin
    /// management screen.
    /// </remarks>
    [HttpGet("detect/cached")]
    [ProducesResponseType(typeof(CachedDetectionResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<CachedDetectionResponse>> GetCachedDetectionAsync(CancellationToken cancellationToken = default)
    {
        GameCacheDetectionService.DetectionOperationResponse? cachedResults = await _gameCacheDetectionService.GetCachedDetectionAsync(cancellationToken);

        if (cachedResults == null)
        {
            return Ok(CachedDetectionResponseBuilder.BuildEmpty());
        }

        var games = cachedResults.Games ?? [];

        return Ok(CachedDetectionResponseBuilder.Build(
            games,
            cachedResults.Services,
            cachedResults.TotalServicesDetected,
            cachedResults.StartTime.AsUtc(),
            slimForDashboard: false,
            diskSummary: cachedResults.DiskSummary,
            summaryComputedAtUtc: cachedResults.SummaryComputedAtUtc,
            detectionStale: await _cacheManagementService.IsDetectionSummaryStaleAsync(cancellationToken: cancellationToken),
            unmappedServices: cachedResults.UnmappedServices));
    }


}
