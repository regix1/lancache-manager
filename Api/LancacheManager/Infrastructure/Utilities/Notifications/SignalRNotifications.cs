// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Typed SignalR notification payloads for consistent type safety across the application.
/// Using records for immutability and concise syntax.
/// </summary>
public static class SignalRNotifications
{
    #region Removal Notifications

    /// <summary>
    /// Notification when game removal starts.
    /// </summary>
    public record GameRemovalStarted(
        Guid OperationId,
        long? SteamAppId,
        string? EpicAppId,
        string GameName,
        string StageKey,
        DateTime Timestamp,
        Dictionary<string, object?>? Context = null,
        string? Service = null,
        string? GameKey = null
    );

    /// <summary>
    /// Notification for game removal progress updates.
    /// </summary>
    public record GameRemovalProgress(
        Guid OperationId,
    long? SteamAppId,
    string? EpicAppId,
        string GameName,
        string StageKey,
        double PercentComplete = 0,
        int? FilesDeleted = null,
        long? BytesFreed = null,
        Dictionary<string, object?>? Context = null,
        string? Service = null,
        string? GameKey = null
    );

    /// <summary>
    /// Notification when game removal completes (success or failure).
    /// </summary>
    public record GameRemovalComplete(
        bool Success,
        Guid OperationId,
    long? SteamAppId,
    string? EpicAppId,
        string StageKey,
        string? GameName = null,
        int FilesDeleted = 0,
        long BytesFreed = 0,
        ulong LogEntriesRemoved = 0,
        Dictionary<string, object?>? Context = null,
        // Additive terminal fields (appended so positional callers are unaffected) — guarantee the
        // shared IOperationComplete contract on the failure/cancel paths.
        string? Error = null,
        bool Canceled = false,
        // The run completed but a failed datasource still holds the files, so the page keeps the entry listed.
        bool EntityKept = false
    ) : IOperationComplete
    {
        Guid? IOperationComplete.OperationId => OperationId;
        OperationStatus IOperationComplete.Status =>
            Canceled ? OperationStatus.Canceled : Success ? OperationStatus.Completed : OperationStatus.Failed;
    }

    /// <summary>
    /// Notification when service removal starts.
    /// </summary>
    public record ServiceRemovalStarted(
        string ServiceName,
        Guid OperationId,
        string StageKey,
        DateTime Timestamp,
        Dictionary<string, object?>? Context = null
    );

    /// <summary>
    /// Notification for service removal progress updates.
    /// </summary>
    public record ServiceRemovalProgress(
        string ServiceName,
        Guid OperationId,
        string StageKey,
        double PercentComplete = 0,
        int? FilesDeleted = null,
        long? BytesFreed = null,
        Dictionary<string, object?>? Context = null
    );

    /// <summary>
    /// Notification when service removal completes.
    /// </summary>
    public record ServiceRemovalComplete(
        bool Success,
        string ServiceName,
        Guid OperationId,
        string StageKey,
        int FilesDeleted = 0,
        long BytesFreed = 0,
        ulong LogEntriesRemoved = 0,
        Dictionary<string, object?>? Context = null,
        // Additive terminal fields (appended so positional callers are unaffected) — guarantee the
        // shared IOperationComplete contract on the failure/cancel paths.
        string? Error = null,
        bool Canceled = false,
        // The run completed but a failed datasource still holds the files, so the page keeps the entry listed.
        bool EntityKept = false
    ) : IOperationComplete
    {
        Guid? IOperationComplete.OperationId => OperationId;
        OperationStatus IOperationComplete.Status =>
            Canceled ? OperationStatus.Canceled : Success ? OperationStatus.Completed : OperationStatus.Failed;
    }

    /// <summary>
    /// Notification for corruption removal started.
    /// </summary>
    public record CorruptionRemovalStarted(
        string Service,
        Guid OperationId,
        string StageKey,
        DateTime Timestamp,
        Dictionary<string, object?>? Context = null,
        string? DetectionMethod = null
    );

    /// <summary>
    /// Notification for corruption removal progress.
    /// </summary>
    public record CorruptionRemovalProgress(
        string Service,
        Guid OperationId,
        string Status,
        string StageKey,
        DateTime Timestamp,
        int FilesProcessed = 0,
        int TotalFiles = 0,
        double PercentComplete = 0,
        Dictionary<string, object?>? Context = null,
        string? DetectionMethod = null
    );

    /// <summary>
    /// Notification when corruption removal completes.
    /// </summary>
    public record CorruptionRemovalComplete(
        bool Success,
        string Service,
        string StageKey,
        Guid? OperationId = null,
        string? Error = null,
        DateTime? Timestamp = null,
        Dictionary<string, object?>? Context = null,
        string? DetectionMethod = null,
        bool Canceled = false
    ) : IOperationComplete
    {
        OperationStatus IOperationComplete.Status => Canceled
            ? OperationStatus.Canceled
            : (Success ? OperationStatus.Completed : OperationStatus.Failed);
    }

    #endregion

    #region Log Processing Notifications

    /// <summary>
    /// Notification when log processing completes (success, failure, or cancellation).
    /// Mirrors the prior <c>SendOperationCompleteAsync</c> wire shape (OperationId / Success / Status /
    /// Message / Canceled + EntriesProcessed / LinesProcessed / Elapsed) so the frontend
    /// <c>LogProcessingCompleteEvent</c> contract is unchanged. <c>StageKey</c> is additive/optional.
    /// Emitted from a single place via <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record LogProcessingComplete(
        Guid? OperationId,
        bool Success,
        Models.OperationStatus Status,
        string Message,
        bool Canceled = false,
        long EntriesProcessed = 0,
        long LinesProcessed = 0,
        double? Elapsed = null,
        string? StageKey = null,
        Dictionary<string, object?>? Context = null,
        string? Datasource = null,
        string? DatabaseError = null
    ) : IOperationComplete
    {
        // No dedicated Error field: on failure the reason rides in Message as a locale key, and the values
        // the key's text names ride in Context, and in Datasource and DatabaseError too.
        string? IOperationComplete.Error => Success ? null : Message;
    }

    /// <summary>
    /// Notification when log removal completes (success, failure, or cancellation).
    /// Mirrors the prior <c>SendOperationCompleteAsync</c> wire shape (OperationId / Success / Status /
    /// Message / Canceled + Service / FilesProcessed / LinesProcessed / LinesRemoved /
    /// DatabaseRecordsDeleted / Datasource) so the frontend <c>LogRemovalCompleteEvent</c> contract is
    /// unchanged. <c>StageKey</c> is additive/optional. Emitted from a single place via
    /// <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record LogRemovalComplete(
        Guid? OperationId,
        bool Success,
        Models.OperationStatus Status,
        string Message,
        string Service,
        bool Canceled = false,
        int FilesProcessed = 0,
        long LinesProcessed = 0,
        long LinesRemoved = 0,
        int DatabaseRecordsDeleted = 0,
        string? Datasource = null,
        string? StageKey = null,
        Dictionary<string, object?>? Context = null
    ) : IOperationComplete
    {
        // No dedicated Error field: on failure the human-readable reason rides in Message.
        string? IOperationComplete.Error => Success ? null : Message;
    }

    #endregion

    #region Detection Notifications

    /// <summary>
    /// Notification for game detection progress.
    /// </summary>
    public record GameDetectionProgress(
        Guid OperationId,
        string Status,
        string StageKey,
        int GamesDetected = 0,
        int ServicesDetected = 0,
        double ProgressPercent = 0,
        Dictionary<string, object?>? Context = null,
        Guid? ParentOperationId = null
    );

    /// <summary>
    /// Notification when game detection completes (success, failure, or cancellation).
    /// Property names/casing mirror the previous anonymous payload exactly (serialized camelCase via
    /// the global <c>JsonNamingPolicy.CamelCase</c>) so the frontend <c>GameDetectionCompleteEvent</c>
    /// contract (status / canceled / totalGamesDetected / totalServicesDetected / newGamesCount /
    /// timestamp) is unchanged. Emitted from a single place via <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record GameDetectionComplete(
        bool Success,
        Guid OperationId,
        string StageKey,
        Models.OperationStatus Status = Models.OperationStatus.Completed,
        bool Canceled = false,
        int? TotalGamesDetected = null,
        int? TotalServicesDetected = null,
        int? NewGamesCount = null,
        DateTime? Timestamp = null,
        Dictionary<string, object?>? Context = null,
        // Additive terminal field (appended so positional callers are unaffected) — guarantees the
        // shared IOperationComplete contract on the failure path.
        string? Error = null,
        Guid? ParentOperationId = null
    ) : IOperationComplete
    {
        Guid? IOperationComplete.OperationId => OperationId;
    }

    /// <summary>
    /// Notification for corruption detection progress.
    /// </summary>
    public record CorruptionDetectionProgress(
        Guid OperationId,
        string Status,
        string StageKey,
        Dictionary<string, object?>? Context = null
    );

    /// <summary>
    /// Notification when corruption detection completes (success, failure, or cancellation).
    /// One record for ALL terminal paths (replaces the prior anon success object + the separate
    /// force-kill <c>CorruptionDetectionCanceled</c> record). Property names mirror the frontend
    /// <c>CorruptionDetectionCompleteEvent</c> contract (status / canceled / error /
    /// totalServicesWithCorruption / totalCorruptedChunks / corruptionCounts).
    /// </summary>
    public record CorruptionDetectionComplete(
        bool Success,
        Guid OperationId,
        string StageKey,
        Models.OperationStatus Status = Models.OperationStatus.Completed,
        bool Canceled = false,
        string? Error = null,
        int TotalServicesWithCorruption = 0,
        int TotalCorruptedChunks = 0,
        Dictionary<string, long>? CorruptionCounts = null,
        string? DetectionMethod = null,
        Dictionary<string, long>? DetectionCounts = null,
        CorruptionScanCoverageResponse? Coverage = null,
        Dictionary<string, object?>? Context = null,
        string? ScanMode = null,
        string? EffectiveScanMode = null,
        string? BaselineStatus = null,
        bool? StateCommitted = null,
        bool? Resumed = null,
        long? FilesDiscovered = null,
        long? FilesProcessed = null,
        long? FilesInspected = null,
        long? FilesReused = null,
        long? FilesRevalidated = null,
        long? InvalidFiles = null,
        long? FilesPruned = null,
        long? FilesPendingRetry = null,
        long? StateEntries = null,
        StructuralScanStatusResponse? ScanSummary = null
    ) : IOperationComplete
    {
        Guid? IOperationComplete.OperationId => OperationId;
    }

    #endregion

    #region Cache Operations

    /// <summary>
    /// Notification for cache clear progress.
    /// </summary>
    public record CacheClearProgress(
        Guid OperationId,
        string Status,
        string StageKey,
        int FilesDeleted = 0,
        long BytesFreed = 0,
        double ProgressPercent = 0,
        Dictionary<string, object?>? Context = null
    );

    /// <summary>
    /// Notification when cache clear completes (success, failure, or cancellation).
    /// Mirrors the prior <c>SendOperationCompleteAsync</c> wire shape (OperationId / Success / Status /
    /// Message / Canceled + FilesDeleted / DirectoriesProcessed / BytesDeleted / DatasourcesCleared /
    /// Duration / Error) so the frontend <c>CacheClearCompleteEvent</c> contract is unchanged.
    /// Every ending sends its <c>StageKey</c>, which the browser requires. Emitted from a single place via
    /// <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record CacheClearComplete(
        Guid? OperationId,
        bool Success,
        Models.OperationStatus Status,
        string Message,
        bool Canceled = false,
        int FilesDeleted = 0,
        int DirectoriesProcessed = 0,
        long BytesDeleted = 0,
        int DatasourcesCleared = 0,
        double? Duration = null,
        string? Error = null,
        string? StageKey = null,
        Dictionary<string, object?>? Context = null
    ) : IOperationComplete;

    /// <summary>
    /// Notification when a cache size scan completes. Replaces the prior <c>new { success = true }</c>
    /// anonymous payload. <c>OperationId</c> is optional because the scheduled scan is not a tracked
    /// operation. Emitted on the <c>CacheScanComplete</c> SignalR event.
    /// </summary>
    public record CacheScanComplete(
        bool Success,
        Guid? OperationId = null,
        // Additive terminal fields (appended so positional callers are unaffected) — guarantee the
        // shared IOperationComplete contract on the failure path.
        string? Error = null,
        bool Canceled = false
    ) : IOperationComplete
    {
        OperationStatus IOperationComplete.Status =>
            Canceled ? OperationStatus.Canceled : Success ? OperationStatus.Completed : OperationStatus.Failed;
    }

    /// <summary>
    /// Notification when a database reset completes on the NORMAL path (success or failure) or via
    /// cancellation. Additive terminal event for db reset (the legacy <c>DatabaseResetProgress</c>
    /// status completion is preserved until the frontend handler migrates). Emitted on the
    /// <c>DatabaseResetComplete</c> SignalR event from a single place via
    /// <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record DatabaseResetComplete(
        Guid? OperationId,
        bool Success,
        string StageKey,
        Models.OperationStatus Status = Models.OperationStatus.Completed,
        bool Canceled = false,
        string? Error = null,
        Dictionary<string, object?>? Context = null
    ) : IOperationComplete;

    #endregion

    #region Mapping / Import Notifications

    /// <summary>
    /// Steam depot mapping start payload. The leading fields are the canonical mapping lifecycle;
    /// the remaining fields preserve the established Steam consumers.
    /// </summary>
    public record DepotMappingStarted(
        string ServiceKey,
        Guid OperationId,
        string StageKey,
        Dictionary<string, object?>? Context,
        Models.DepotScanMode ScanMode,
        DateTime Timestamp,
        string Status = "running",
        double PercentComplete = 0,
        int TotalApps = 0,
        int ProcessedApps = 0
    );

    /// <summary>
    /// Steam depot mapping progress payload. Platform-specific counters remain top-level for existing
    /// consumers while the canonical fields make the event usable by the shared mapping lifecycle.
    /// </summary>
    public record DepotMappingProgress(
        string ServiceKey,
        Guid OperationId,
        string Status,
        string StageKey,
        double PercentComplete,
        Dictionary<string, object?>? Context,
        Models.DepotScanMode ScanMode,
        DateTime Timestamp,
        int TotalApps = 0,
        int ProcessedApps = 0,
        int TotalBatches = 0,
        int ProcessedBatches = 0,
        int DepotMappingsFound = 0,
        int FailedBatches = 0,
        int RemainingApps = 0,
        bool IsReconnecting = false,
        int? ReconnectAttempt = null,
        int? MaxReconnectAttempts = null,
        int ProcessedMappings = 0,
        int TotalMappings = 0,
        int MappingsApplied = 0
    );

    /// <summary>
    /// Notification when the Steam depot mapping scan completes (success, failure, or cancellation).
    /// Property names/casing mirror the previous anonymous payloads emitted on the
    /// <c>DepotMappingComplete</c> SignalR event (serialized camelCase via the global
    /// <c>JsonNamingPolicy.CamelCase</c>): success carried
    /// <c>success / totalMappings / downloadsUpdated / scanMode / timestamp</c>;
    /// cancel carried <c>operationId / success / canceled / timestamp</c>;
    /// error carried <c>success / error / timestamp</c>. <c>OperationId</c> is
    /// additive on the success/error paths (the prior anon omitted it there) and optional everywhere.
    /// The text a reader shows comes from <c>StageKey</c> and <c>Context</c>, so no English
    /// <c>message</c> rides beside them. Emitted from a single place via <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record DepotMappingComplete(
        Guid? OperationId,
        bool Success,
        OperationStatus Status,
        bool Canceled = false,
        int? TotalMappings = null,
        int? DownloadsUpdated = null,
        Models.DepotScanMode? ScanMode = null,
        string? Error = null,
        DateTime? Timestamp = null,
        string StageKey = "signalr.depotMapping.completed",
        double PercentComplete = 100,
        Dictionary<string, object?>? Context = null,
        int? DepotMappingsFound = null,
        int? TotalApps = null,
        int? TotalBatches = null
    ) : IOperationComplete
    {
        public string ServiceKey => "depotMapping";
    }

    /// <summary>
    /// Xbox device-code authentication state. Authentication can precede a mapping run, so it uses
    /// its own compatibility event instead of impersonating tracked mapping progress.
    /// </summary>
    public record XboxMappingAuthStateChanged(
        Guid OperationId,
        OperationStatus Status,
        string StageKey,
        string? Message = null,
        string? Error = null,
        Dictionary<string, object?>? Context = null
    );

    /// <summary>
    /// An integration sign-in ended. Only the attempt id goes out: the browser that started it reads the ending by that id,
    /// which only its own caller can read.
    /// </summary>
    public record IntegrationLoginEnded(Guid AttemptId);

    /// <summary>
    /// Compatibility DTO for Epic catalog mapping completion payloads. The canonical mapping
    /// lifecycle emits its terminal payload on the dedicated <c>EpicMappingComplete</c> event.
    /// </summary>
    public record EpicMappingComplete(
        Guid? OperationId,
        bool Success,
        Models.OperationStatus Status,
        string StageKey,
        double PercentComplete = 100.0,
        int GamesDiscovered = 0,
        bool Canceled = false,
        string? Error = null,
        Dictionary<string, object?>? Context = null,
        string? Message = null
    ) : IOperationComplete;

    /// <summary>
    /// Notification when a data import completes (success, failure, or cancellation). The card reads
    /// <c>StageKey</c> on every path, with the failure's values in <c>Context</c>; <c>Message</c> is the
    /// import's own English summary when it wrote one and is absent otherwise (a force stop, a request
    /// refused before the import began). Emitted from a single place via <c>OperationInfo.OnTerminalEmit</c>.
    /// </summary>
    public record DataImportComplete(
        Guid OperationId,
        bool Success,
        string StageKey,
        string? Message = null,
        bool Canceled = false,
        ulong? RecordsImported = null,
        ulong? RecordsSkipped = null,
        ulong? RecordsErrors = null,
        ulong? TotalRecords = null,
        Dictionary<string, object?>? Context = null
    ) : IOperationComplete
    {
        Guid? IOperationComplete.OperationId => OperationId;
        OperationStatus IOperationComplete.Status =>
            Canceled ? OperationStatus.Canceled : Success ? OperationStatus.Completed : OperationStatus.Failed;
        // No dedicated Error field: on failure the reason is the stage key the run ended on.
        string? IOperationComplete.Error => Success ? null : StageKey;
    }

    #endregion

    #region Events

    /// <summary>
    /// Sent with DownloadsRefresh by a write that changed download, client or detection rows of any
    /// age, a repair step that ends after its run's Complete event included, so every dashboard range
    /// expires, not only live.
    /// </summary>
    public record HistoryRefresh;

    #endregion
}
