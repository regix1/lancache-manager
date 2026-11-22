using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// When the database connection breaks after the server applied the reset's commit, the rows are gone but the
/// reset ends failed and none of the events it sends after the commit goes out. The open pages then read again
/// from the failed report alone, and only the pages whose data the reset covered may do so, so that report has to
/// name the reset's tables.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetFailedEndingNamesItsTablesTests
{
    [Fact]
    public async Task AResetWhoseCommitReplyIsLost_NamesItsTablesInItsFailedReportAsync()
    {
        string[] tables = ["Events", "UserPreferences"];
        var reached = false;
        var wrong = new List<string>();

        // The reset's delete is one of its first commits; each is tried until the reply of the one that deleted the
        // events is the one lost.
        for (var commit = 1; commit <= 4 && !reached; commit++)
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
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var sent = (RecordingNotificationProxy)(object)notifications;
            await using var serviceContext = await database.Factory.CreateDbContextAsync();
            await using var app = DatabaseResetSessionsClearedTests.NewApp();
            var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(
                database, serviceContext, app, notifications, new ResetCommitFault(commit, after: true));

            await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [.. tables], CancellationToken.None);

            if (tracker.GetOperation(operationId)!.Status != OperationStatus.Failed
                || DatabaseResetRefetchEventsTests.CountRows(database, "Events") != 0)
            {
                continue;
            }

            reached = true;
            var failedReports = sent.Invocations
                .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
                    && Equals(call.Args[0], SignalREvents.DatabaseResetProgress)
                    && call.Args[1] is DatabaseResetProgress { Status: OperationStatus.Failed })
                .Select(call => (DatabaseResetProgress)call.Args[1]!)
                .ToList();
            if (failedReports.Count == 0)
            {
                wrong.Add("the reset sent no failed DatabaseResetProgress, so no page hears that it ended");
                continue;
            }

            var resetTables = typeof(DatabaseResetProgress).GetProperty("ResetTables");
            if (resetTables is null)
            {
                wrong.Add("DatabaseResetProgress carries no ResetTables, so no page can tell whether the failed reset "
                    + "deleted its rows: each one either keeps showing deleted rows or reads again after every failed reset");
                continue;
            }

            foreach (var report in failedReports)
            {
                var named = (resetTables.GetValue(report) as IEnumerable<string>)?.Order(StringComparer.Ordinal).ToList();
                if (named is null || !named.SequenceEqual(tables.Order(StringComparer.Ordinal)))
                {
                    wrong.Add($"the failed report names {(named is null ? "no tables" : string.Join(", ", named))} "
                        + $"where the reset covered {string.Join(", ", tables)}");
                }
            }
        }

        Assert.True(reached, "no commit's reply was lost after the events were deleted, so this test proves nothing");
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
