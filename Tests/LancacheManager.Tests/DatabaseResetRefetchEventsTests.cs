using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// Open pages read the client groups and the prefill cached apps again when they hear <c>ClientGroupsCleared</c>
/// or <c>PrefillCacheChanged</c>. A reset deletes those rows inside one transaction that a cancel rolls back, so
/// the pages may be told only once the delete is committed: told earlier, their reread still finds the rows, and
/// after a rollback they were told about a delete that never happened.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetRefetchEventsTests
{
    [Theory]
    [InlineData("ClientGroups", SignalREvents.ClientGroupsCleared)]
    [InlineData("PrefillCachedDepots", SignalREvents.PrefillCacheChanged)]
    [InlineData("PrefillCachedApps", SignalREvents.PrefillCacheChanged)]
    public async Task AResetTellsThePagesOnlyOnceTheirRereadFindsNoRowsAsync(string table, string eventName)
    {
        await using var database = await TestDatabase.CreateAsync();
        await EventWindowLinkTests.SeedAsync(
            database,
            new ClientGroup { Nickname = "Living room", CreatedAtUtc = DateTime.UtcNow },
            new PrefillCachedApp { Platform = PrefillPlatform.Steam, AppId = "440", CachedAtUtc = DateTime.UtcNow });
        var notifications = DispatchProxy.Create<ISignalRNotificationService, CancelOrRereadProxy>();
        var sent = (CancelOrRereadProxy)(object)notifications;
        sent.Database = database;
        sent.Table = table;
        sent.EventName = eventName;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [table], CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.True(sent.RowsReadOnSend is not null, $"the completed {table} reset never sent {eventName}, so no open page drops the deleted rows");
        Assert.True(
            sent.RowsReadOnSend == 0,
            $"the {table} reset sent {eventName} while a page's reread still found {sent.RowsReadOnSend} row(s), so the page keeps showing them");
    }

    [Theory]
    [InlineData("ClientGroups", SignalREvents.ClientGroupsCleared)]
    [InlineData("PrefillCachedDepots", SignalREvents.PrefillCacheChanged)]
    [InlineData("PrefillCachedApps", SignalREvents.PrefillCacheChanged)]
    public async Task AResetCanceledAfterTheDeleteTellsNoPageAsync(string table, string eventName)
    {
        await using var database = await TestDatabase.CreateAsync();
        await EventWindowLinkTests.SeedAsync(
            database,
            new ClientGroup { Nickname = "Living room", CreatedAtUtc = DateTime.UtcNow },
            new PrefillCachedApp { Platform = PrefillPlatform.Steam, AppId = "440", CachedAtUtc = DateTime.UtcNow });
        using var cancel = new CancellationTokenSource();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, CancelOrRereadProxy>();
        var sent = (CancelOrRereadProxy)(object)notifications;
        sent.Database = database;
        sent.Table = table;
        sent.EventName = eventName;
        sent.Cancel = cancel;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, [table], cancel.Token);

        Assert.True(cancel.IsCancellationRequested, $"the reset never reported the {table} delete, so the cancel never ran after it");
        Assert.Equal(OperationStatus.Canceled, tracker.GetOperation(operationId)!.Status);
        Assert.Equal(1, CountRows(database, table));
        Assert.DoesNotContain(sent.Invocations, call =>
            call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
            && Equals(call.Args[0], eventName));
    }

    internal static int CountRows(TestDatabase database, string table)
    {
        using var read = database.Factory.CreateDbContext();
        return table switch
        {
            "ClientGroups" => read.ClientGroups.Count(),
            "Events" => read.Events.Count(),
            _ => read.PrefillCachedApps.Count()
        };
    }

    /// <summary>
    /// Records every send. With <see cref="Cancel"/> set it cancels the reset when the reset reports the
    /// <see cref="CancelStageKey"/> stage, by default its table cleared, which runs after the delete and before the
    /// commit; it also counts the table's rows the way a page's reread does when <see cref="EventName"/> goes out.
    /// </summary>
    internal class CancelOrRereadProxy : RecordingNotificationProxy
    {
        public TestDatabase? Database { get; set; }

        public string? Table { get; set; }

        public string? EventName { get; set; }

        public CancellationTokenSource? Cancel { get; set; }

        public string CancelStageKey { get; set; } = "signalr.dbReset.clearedTable";

        public int? RowsReadOnSend { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Cancel is not null && args is [_, DatabaseResetProgress progress] && progress.StageKey == CancelStageKey)
                Cancel.Cancel();

            if (targetMethod?.Name == nameof(ISignalRNotificationService.NotifyAllAsync)
                && args is [string sentEvent, ..]
                && sentEvent == EventName)
            {
                RowsReadOnSend = CountRows(Database!, Table!);
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
