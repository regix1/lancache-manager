using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A page reloaded while a corruption removal runs rebuilds its card from GET <c>/api/cache/removals/active</c>.
/// The card's starting text names how the files were found ("Starting invalid cache-file removal" for a
/// structural scan, "Starting corruption cleanup" for repeated misses), so the recovered removal must carry the
/// detection method its run was started with.
/// </summary>
public sealed class RecoveredCorruptionRemovalMethodTests
{
    [Fact]
    public void ARecoveredCorruptionRemovalCarriesTheDetectionMethodItWasStartedWith()
    {
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            NullLogger<UnifiedOperationTracker>.Instance);
        var started = new Dictionary<Guid, CorruptionDetectionMethod>();
        foreach (var (service, method) in new[]
                 {
                     ("steam", CorruptionDetectionMethod.Structural),
                     ("epicgames", CorruptionDetectionMethod.RepeatedMiss)
                 })
        {
            var metrics = CacheController.CreateCorruptionRemovalMetadata(new CorruptionRemovalSelection
            {
                ScanId = Guid.NewGuid(),
                ScanStartedUtc = "2026-11-30T10:00:00Z",
                DetectionMethod = method,
                Service = service
            });
            var operationId = tracker.RegisterOperation(
                OperationType.CorruptionRemoval, $"Corruption removal: {service}", new CancellationTokenSource(), metrics);
            started[operationId] = method;
        }

        var body = Assert.IsType<AllActiveRemovalsResponse>(Assert.IsType<OkObjectResult>(
            CacheFileRemovalScopeTests.NewCacheController(tracker).GetAllActiveRemovals()).Value);

        var recovered = body.CorruptionRemovals!.ToList();
        Assert.Equal(started.Count, recovered.Count);
        var wrong = recovered
            .Where(removal => removal.DetectionMethod != started[removal.OperationId].ToWireString())
            .Select(removal => $"the {started[removal.OperationId].ToWireString()} removal of {removal.Service} was "
                + $"recovered with detection method {removal.DetectionMethod ?? "none"}")
            .ToList();
        Assert.True(
            wrong.Count == 0,
            string.Join("; ", wrong)
            + ", so a reloaded page starts the card with the repeated-miss text until the first progress event");
    }
}
