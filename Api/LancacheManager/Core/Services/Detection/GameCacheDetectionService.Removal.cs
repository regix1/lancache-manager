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
        CancellationToken cancellationToken = default)
    {
        var result = await _detectionDataService.RemoveServiceFromCacheAsync(
            serviceName,
            requireNoLoggedUrls,
            cancellationToken);
        if (result.DetectionDeleted)
        {
            InvalidateDetectionCache();
        }

        return result;
    }

    public async Task RemoveNamedGameFromCacheAsync(string service, string gameKey)
    {
        await _detectionDataService.RemoveNamedGameFromCacheAsync(service, gameKey);
        InvalidateDetectionCache();
    }

    public async Task RemoveEpicGameFromCacheAsync(string epicAppId)
    {
        await _detectionDataService.RemoveEpicGameFromCacheAsync(epicAppId);
        InvalidateDetectionCache();
    }
}
