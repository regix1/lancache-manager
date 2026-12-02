using System.Reflection;
using System.Runtime.ExceptionServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// An unmapped-file removal tells the page it ended once its files are deleted, even when the cache generation it
/// marks afterwards fails to save, so the page drops the files it removed from its list.
/// </summary>
public sealed class UnmappedRemovalGenerationBumpFailureTests
{
    [Fact]
    public async Task ARemovalWhoseGenerationSaveFailsStillTellsThePageItEndedAsync()
    {
        await using var run = await UnmappedFileRemovalTests.Run.CreateAsync();
        var state = run.Repairs.StateService;
        var bumpFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bumps = 0;
        CacheScanGateHarness.SetField(run.Service, "_stateService", CacheScanGateHarness.CreateProxy<IStateService>(
            (method, args) =>
            {
                // The removal marks the generation when it starts and again once its files are deleted; the second
                // save fails.
                if (method.Name != nameof(IStateService.BumpCacheGenerationAsync) || Interlocked.Increment(ref bumps) == 1)
                {
                    try
                    {
                        return method.Invoke(state, args);
                    }
                    catch (TargetInvocationException exception) when (exception.InnerException is not null)
                    {
                        ExceptionDispatchInfo.Throw(exception.InnerException);
                        throw;
                    }
                }
                bumpFailed.TrySetResult();
                return Task.FromException(new ServiceUnavailableException("Injected state save failure."));
            }));

        var id = (await run.Service.StartUnmappedFileRemovalAsync(new UnmappedFilesLimits(10, 1_000_000)))!.Value;
        await bumpFailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The card ends before the second save, and a finished card is later dropped from the tracker.
        var operation = run.Repairs.Tracker.GetOperation(id)!;
        Assert.True(
            operation.Status == OperationStatus.Completed,
            $"the removal ended {operation.Status} ({operation.Message}) before its generation save");

        var ended = run.Notifications.WhenEventAsync(SignalREvents.UnmappedFileRemovalComplete);
        var told = await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(10))) == ended;
        Assert.True(told, "an unmapped removal whose cache generation failed to save never told the page it ended, so the removed files stay listed");
    }
}
