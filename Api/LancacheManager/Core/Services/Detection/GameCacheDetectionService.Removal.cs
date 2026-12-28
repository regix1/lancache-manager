// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

public partial class GameCacheDetectionService
{
    public async Task RemoveGameFromCacheAsync(long steamAppId)
    {
        await _detectionDataService.RemoveGameFromCacheAsync(steamAppId);
        InvalidateDetectionCache();
    }

    public async Task<(bool DetectionDeleted, bool PrefillChanged)> RemoveServiceFromCacheAsync(
        string serviceName,
        bool requireNoLoggedUrls = false,
        DateTime? endedBeforeUtc = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _detectionDataService.RemoveServiceFromCacheAsync(
            serviceName,
            requireNoLoggedUrls,
            endedBeforeUtc,
            cancellationToken);
        if (result.DetectionDeleted)
        {
            InvalidateDetectionCache();
        }

        return result;
    }

    public async Task RemoveNamedGameFromCacheAsync(string service, string gameKey, DateTime? endedBeforeUtc = null)
    {
        await _detectionDataService.RemoveNamedGameFromCacheAsync(service, gameKey, endedBeforeUtc);
        InvalidateDetectionCache();
    }

    public async Task RemoveEpicGameFromCacheAsync(string epicAppId, DateTime? endedBeforeUtc = null)
    {
        await _detectionDataService.RemoveEpicGameFromCacheAsync(epicAppId, endedBeforeUtc);
        InvalidateDetectionCache();
    }
}
