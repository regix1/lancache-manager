// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Controllers;

/// <summary>
/// Request guards shared by the cache and game removal routes. CacheController and GamesController
/// have different constructors and dependency sets, so each guard takes the services it needs as
/// arguments instead of reaching for fields on a base class.
/// </summary>
internal static class CacheRouteGuards
{
    /// <summary>
    /// Duplicate of the service-level capability guard for UX: key-dependent endpoints
    /// (corruption detection/removal, service and game cache removal, eviction removal) reject with
    /// a clear message instead of failing deep inside the operation. The mutating services
    /// revalidate again at execution time — this check is presentation, not the safety net. The
    /// refusal names its reason by key, so the page shows it in the reader's language.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing method name is retained.")]
    internal static async Task<BadRequestObjectResult?> DenyIfKeyDependentUnavailable(
        DatasourceCapabilityService capabilityService,
        CancellationToken cancellationToken)
    {
        // Each datasource's log-mount ask runs side by side under its own limit, so slow mounts do not stack.
        string? denial = await capabilityService.CheckAllCanMapLogicalObjectsAsync(cancellationToken);
        return denial == null
            ? null
            : new BadRequestObjectResult(new ErrorResponse
            {
                Error = denial,
                StageKey = "errors.corruption.keySchemeUnavailable"
            });
    }

    /// <summary>
    /// Checks cache and logs directory write permissions.
    /// Returns a BadRequest result naming the reason by key (see <see cref="WriteRefusal"/>), or null when the cache
    /// files can be deleted (a full cache disk included) and the logs are writable.
    /// Logs a warning with the given context.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "The existing method name is retained.")]
    internal static async Task<BadRequestObjectResult?> EnsureDirectoriesWritable(
        IPathResolver pathResolver,
        ILogger logger,
        string operationDescription,
        string logContext,
        CancellationToken cancellationToken)
    {
        // The path resolvers tell a full disk from a permission denial; a resolver without the typed probe
        // answers only whether each directory is writable. Both mount probes run side by side under their own
        // mount kind so a stalled cache mount never hangs and two stalls still finish within one limit.
        var typed = pathResolver as PathResolverBase;
        string cacheDirectory = pathResolver.GetCacheDirectory();
        string logsDirectory = pathResolver.GetLogsDirectory();
        Task<DirectoryWriteAccess> cacheAccessTask = LogMount.AskAsync(
            () => typed?.GetDirectoryWriteAccess(cacheDirectory)
                ?? (pathResolver.IsCacheWritable() ? DirectoryWriteAccess.Writable : DirectoryWriteAccess.Indeterminate),
            cacheDirectory,
            MountKind.Cache,
            cancellationToken);
        Task<DirectoryWriteAccess> logsAccessTask = LogMount.AskAsync(
            () => typed?.GetDirectoryWriteAccess(logsDirectory)
                ?? (pathResolver.IsLogsWritable() ? DirectoryWriteAccess.Writable : DirectoryWriteAccess.Indeterminate),
            logsDirectory,
            MountKind.Logs,
            cancellationToken);
        await Task.WhenAll(cacheAccessTask, logsAccessTask);
        DirectoryWriteAccess cacheAccess = await cacheAccessTask;
        DirectoryWriteAccess logsAccess = await logsAccessTask;
        var cacheWritable = cacheAccess == DirectoryWriteAccess.Writable;
        var logsWritable = logsAccess == DirectoryWriteAccess.Writable;
        // Every route behind this check only deletes in the cache folder, which a full disk allows and needs to get
        // space back; its log rewrite writes a new file, which a full logs disk refuses.
        var cacheRemovable = ResolvedDatasource.FilesRemovable(cacheWritable, cacheAccess);

        if (cacheRemovable && logsWritable)
            return null;

        var refused = new List<DirectoryWriteAccess>();
        var errors = new List<string>();
        if (!cacheRemovable)
        {
            refused.Add(cacheAccess);
            errors.Add($"cache directory {FolderRefusal(cacheAccess)}");
        }
        if (!logsWritable)
        {
            refused.Add(logsAccess);
            errors.Add($"logs directory {FolderRefusal(logsAccess)}");
        }

        var refusal = WriteRefusal($"Cannot {operationDescription}: {string.Join(" and ", errors)}.", refused);
        logger.LogWarning("{Context} Permission check failed: {Error}", logContext, refusal.Error);
        return new BadRequestObjectResult(refusal);
    }

    /// <summary>
    /// How a cache or logs folder that cannot be written is named in a refusal, by the reason its write probe gave.
    /// </summary>
    internal static string FolderRefusal(DirectoryWriteAccess access) => access switch
    {
        DirectoryWriteAccess.DirectoryMissing => "does not exist",
        DirectoryWriteAccess.DiskFull => "has no free disk space",
        DirectoryWriteAccess.ReadOnlyMount => "is mounted read-only",
        DirectoryWriteAccess.OwnershipOrModeDenied => "is read-only",
        _ => "could not be checked for write access"
    };

    /// <summary>
    /// The refusal for folders that cannot be written, named by one reason so the page shows it by key. Only an
    /// ownership or mode denial gets the PUID/PGID advice: a missing folder needs its mount or path fixed, a
    /// read-only mount is a choice made in the volume, a full disk needs space, and a folder the probe could not
    /// check may answer the next try. When several folders refuse, the reason a person must fix first wins.
    /// </summary>
    internal static ErrorResponse WriteRefusal(string refusal, IReadOnlyCollection<DirectoryWriteAccess> refused)
    {
        var (advice, stageKey) =
            refused.Contains(DirectoryWriteAccess.OwnershipOrModeDenied)
                ? (" This is typically caused by incorrect PUID/PGID settings in your docker-compose.yml. " +
                    $"The lancache container is configured to run as UID/GID {ContainerEnvironment.UidGid} (configured via PUID/PGID environment variables).",
                    "errors.corruption.datasourceNotWritable")
                : refused.Contains(DirectoryWriteAccess.DirectoryMissing)
                    ? (string.Empty, "errors.corruption.datasourceFolderMissing")
                    : refused.Contains(DirectoryWriteAccess.ReadOnlyMount)
                        ? (" The folder is mounted read-only; remove the read-only flag (:ro) from its volume to allow removals.",
                            "errors.corruption.datasourceReadOnlyMount")
                        : refused.All(access => access == DirectoryWriteAccess.DiskFull)
                            ? (" Free some space, then try again; no ownership (PUID/PGID) change is needed.", "errors.cache.diskFull")
                            : (" Write access could not be checked; try again in a moment.", "errors.corruption.datasourceUnchecked");
        return new ErrorResponse { Error = refusal + advice, StageKey = stageKey };
    }

    /// <summary>
    /// Refuses a cache-file deletion unless the caller declared that scope. Returns a BadRequest
    /// result when the declared scope is missing or is anything other than
    /// <see cref="CacheRemovalScope.CacheFiles"/>, or null when the caller asked for a cache-file
    /// deletion.
    /// </summary>
    /// <remarks>
    /// The evicted-items panel removes records, not files, and reached a cache-file route once
    /// because nothing on the wire distinguished the two intents. Refusing an undeclared scope
    /// keeps a caller that means <see cref="CacheRemovalScope.EvictedRecords"/> from wiping cached
    /// files. Every route that unlinks files calls this first, ahead of every other check.
    /// </remarks>
    internal static BadRequestObjectResult? EnsureCacheFileScopeDeclared(
        ILogger logger,
        string? scope,
        string logContext)
    {
        if (string.Equals(scope, CacheRemovalScope.CacheFiles, StringComparison.Ordinal))
        {
            return null;
        }

        logger.LogWarning(
            "{Context} Refused: removal scope '{Scope}' does not authorize deleting cache files",
            logContext,
            string.IsNullOrWhiteSpace(scope) ? "(none)" : scope);

        return new BadRequestObjectResult(ApiResponse.Error(
            $"This route deletes cache files. Send scope={CacheRemovalScope.CacheFiles} to confirm that, " +
            $"or use the evicted routes for a {CacheRemovalScope.EvictedRecords} removal."));
    }
}
