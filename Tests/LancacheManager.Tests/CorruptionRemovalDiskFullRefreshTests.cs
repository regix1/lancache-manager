using System.Collections;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// The permission monitor stores a logs folder's new state on the shared datasource while a corruption removal's
/// permission check reads it. Wherever that store lands beside the check, the check must decide from one state: it
/// lets the removal run (the folder was writable) or refuses it as a full disk. It never refuses with the read-only
/// key and the PUID/PGID advice, which fits neither state.
/// </summary>
public sealed class CorruptionRemovalDiskFullRefreshTests
{
    [Fact]
    public void CorruptionRemovalCheck_ALogsDiskFillingAtAnyPoint_RefusesOnlyAsAFullDisk()
    {
        var check = typeof(CacheController).GetMethod("CheckDatasourcesWritable", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var controller = CacheFileRemovalScopeTests.NewCacheController();
        var broken = new List<string>();
        var refreshPoints = 0;
        // Point 0 stores the full disk before the check; point k stores it as the check walks the candidates for the
        // k-th time, and a point past the check's last walk stores it after the check.
        for (var refreshAt = 0; refreshAt <= refreshPoints + 1; refreshAt++)
        {
            var datasource = new ResolvedDatasource
            {
                Name = "default",
                CachePath = "/cache",
                LogPath = "/logs",
                CacheWriteAccess = DirectoryWriteAccess.Writable,
                LogsWriteAccess = DirectoryWriteAccess.Writable
            };
            var candidates = new WalkHook([new CorruptionCandidate { Evidence = new RepeatedMissCorruptionEvidence() }]);
            var refreshed = false;
            void Refresh()
            {
                // The datasource refresh stores the probe's access value (DatasourceService), which every flag derives from.
                datasource.LogsWriteAccess = DirectoryWriteAccess.DiskFull;
                refreshed = true;
            }

            if (refreshAt == 0)
                Refresh();
            else
                candidates.OnWalk = walk => { if (walk == refreshAt) Refresh(); };
            var selection = new CorruptionRemovalSelection
            {
                ScanStartedUtc = "2026-12-01T00:00:00Z",
                DetectionMethod = CorruptionDetectionMethod.RepeatedMiss,
                Service = "steam",
                CandidatesByDatasource = new Dictionary<string, IReadOnlyList<CorruptionCandidate>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["default"] = candidates
                }
            };

            var refusal = (ValidationException?)check.Invoke(controller, [new List<ResolvedDatasource> { datasource }, new[] { selection }, "steam"]);
            refreshPoints = Math.Max(refreshPoints, candidates.Walks);
            var place = refreshAt == 0 ? "before the check" : refreshed ? $"at the check's walk {refreshAt}" : "after the check";
            if (refusal is not null && refusal.StageKey != "errors.cache.diskFull")
            {
                broken.Add($"the logs disk filled {place}: the removal was refused with {refusal.StageKey}, the read-only "
                    + "key and its PUID/PGID advice, though the folder was never read-only");
            }
            if (refreshAt == 0 && refusal is null)
                broken.Add("the logs disk was full before the check, yet the check let the removal run");
        }

        Assert.True(refreshPoints > 0, "the check never walked the candidates, so no refresh landed inside it");
        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    /// <summary>Candidates that count each walk over them and run <see cref="OnWalk"/> as a walk starts.</summary>
    private sealed class WalkHook(List<CorruptionCandidate> items) : IReadOnlyList<CorruptionCandidate>
    {
        public Action<int>? OnWalk { get; set; }

        public int Walks { get; private set; }

        public int Count => items.Count;

        public CorruptionCandidate this[int index] => items[index];

        public IEnumerator<CorruptionCandidate> GetEnumerator()
        {
            Walks++;
            OnWalk?.Invoke(Walks);
            return items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
