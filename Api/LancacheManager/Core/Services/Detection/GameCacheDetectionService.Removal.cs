namespace LancacheManager.Core.Services;

public partial class GameCacheDetectionService
{
    public async Task RemoveGameFromCacheAsync(long steamAppId)
    {
        await _detectionDataService.RemoveGameFromCacheAsync(steamAppId);
        InvalidateDetectionCache();
    }

    public async Task RemoveServiceFromCacheAsync(string serviceName)
    {
        await _detectionDataService.RemoveServiceFromCacheAsync(serviceName);
        InvalidateDetectionCache();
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
