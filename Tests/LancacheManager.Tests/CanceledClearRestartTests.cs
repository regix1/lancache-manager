using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A cache clear the app stopped in the middle of canceling ends at the next start, as one stopped while
/// running does, so its saved row gets an end time and the history cleanup can remove it.
/// </summary>
public sealed class CanceledClearRestartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcm-clear-restart", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A temp tree the OS still holds open is not this test's concern.
        }
    }

    [Fact]
    public async Task AClearStoppedWhileCancelingEndsCanceledWithAnEndTimeAtTheNextStartAsync()
    {
        var clearId = Guid.NewGuid();
        // The state service under ClearRun keeps its operation files where its resolver names each folder after
        // the method asked (OperationRepairTests.RepairPathResolver); that folder must exist for the row to be saved.
        Directory.CreateDirectory(Path.Combine(_root, "state", "GetOperationsDirectory"));
        await using (var before = await CacheClearRestoredWordingTests.ClearRun.CreateAsync(_root, start: false))
        {
            before.State.UpdateCacheClearOperations(operations => operations.Add(new CacheClearOperation
            {
                Id = clearId,
                Status = OperationStatus.Canceling,
                Message = "signalr.cacheClear.canceling",
                StartTime = DateTime.UtcNow.AddMinutes(-5)
            }));
        }

        // The app starts again over the same data folder.
        await using var restarted = await CacheClearRestoredWordingTests.ClearRun.CreateAsync(_root, start: false);

        var saved = Assert.Single(restarted.State.GetCacheClearOperations(), operation => operation.Id == clearId);
        Assert.True(saved.Status == OperationStatus.Canceled && saved.EndTime != null,
            $"A clear the app stopped while canceling reads {saved.Status} with end time [{saved.EndTime:O}] " +
            "after a restart, so its card says canceling forever");
    }
}
