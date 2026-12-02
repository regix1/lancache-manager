using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A person cancels a database reset at its commit. A cancel that reaches the commit before it is sent rolls the
/// delete back; one that lands while the commit's answer is still on the wire cannot, because the server committed.
/// Either way the reset has to report what is stored: Canceled with the rows kept, or Completed with them deleted,
/// since the dashboard refetches only after a completed reset.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class CanceledResetCommitTests
{
    /// <summary>When the Cancel click lands: before the delete's commit is sent, or while its answer is out.</summary>
    public enum CancelLands
    {
        BeforeTheCommitIsSent,
        WhileTheCommitAnswerIsOut
    }

    [Fact]
    public async Task AResetCanceledAtItsCommitReportsWhatTheDatabaseKeptAsync()
    {
        var wrong = new List<string>();
        foreach (var lands in Enum.GetValues<CancelLands>())
        {
            await using var database = await TestDatabase.CreateAsync();
            await EventWindowLinkTests.SeedAsync(database, new Event
            {
                Name = "LAN Party",
                StartTimeUtc = DateTime.UtcNow.AddHours(-1),
                EndTimeUtc = DateTime.UtcNow.AddHours(1),
                CreatedAtUtc = DateTime.UtcNow.AddHours(-1),
                ColorIndex = 1
            });
            using var cancel = new CancellationTokenSource();
            // The reset's second commit is its delete.
            var commit = new ResetCommitFault(2, after: lands == CancelLands.WhileTheCommitAnswerIsOut, cancel);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            await using var serviceContext = await database.Factory.CreateDbContextAsync();
            await using var app = DatabaseResetSessionsClearedTests.NewApp();
            var (service, tracker, operationId) =
                DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications, commit);

            await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["Events"], cancel.Token);

            var status = tracker.GetOperation(operationId)!.Status;
            var stored = DatabaseResetRefetchEventsTests.CountRows(database, "Events");
            if (!cancel.IsCancellationRequested)
                wrong.Add($"{lands}: the reset never reached its delete's commit (it ended {status}), so this order proves nothing");
            else if (stored == 0 && status != OperationStatus.Completed)
                wrong.Add($"{lands}: the reset's delete committed and the event is gone, yet the reset was reported {status}, "
                    + "so the dashboard skips its refetch and keeps showing the deleted rows");
            else if (stored > 0 && status != OperationStatus.Canceled)
                wrong.Add($"{lands}: the delete was rolled back and the event is still stored, yet the reset was reported {status}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
