using System.Data.Common;
using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LancacheManager.Tests;

/// <summary>
/// Every open browser empties its event list and its download event labels when it hears <c>EventsCleared</c>, and
/// reads the events again at once. A reset deletes the events inside one transaction that a cancel or a failure
/// rolls back, so the browsers may be told only once the delete is committed: told earlier, their reread still
/// finds the events, and after a rollback their labels stay empty while the events still exist.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class DatabaseResetEventsClearedTests
{
    [Fact]
    public async Task AnEventsResetTellsTheBrowsersOnlyOnceTheirRereadFindsNoEventsAsync()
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
        var notifications = DispatchProxy.Create<ISignalRNotificationService, DatabaseResetRefetchEventsTests.CancelOrRereadProxy>();
        var sent = (DatabaseResetRefetchEventsTests.CancelOrRereadProxy)(object)notifications;
        sent.Database = database;
        sent.Table = "Events";
        sent.EventName = SignalREvents.EventsCleared;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) =
            DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications);

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["Events"], CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        Assert.True(
            sent.RowsReadOnSend is not null,
            "the completed reset never sent EventsCleared, so no open page drops the deleted events");
        Assert.True(
            sent.RowsReadOnSend == 0,
            $"the reset sent EventsCleared while a browser's reread still found {sent.RowsReadOnSend} event(s), "
            + "so the Events page and the Downloads event picker keep listing the deleted events until a reload");
    }

    [Fact]
    public async Task AnEventsResetThatDoesNotCommitTellsNoBrowserTheEventsAreGoneAsync()
    {
        var wrong = new List<string>();
        var rolledBack = 0;
        foreach (var step in Enum.GetValues<ResetStep>())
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
            var gate = new ResetStepGate(step, cancel);
            IInterceptor interceptor = step == ResetStep.CommitFails ? new ResetCommitFault(2, after: false) : gate;
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var sent = (RecordingNotificationProxy)(object)notifications;
            await using var serviceContext = await database.Factory.CreateDbContextAsync();
            await using var app = DatabaseResetSessionsClearedTests.NewApp();
            var (service, tracker, operationId) =
                DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifications, interceptor);

            await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["Events"], cancel.Token);

            var status = tracker.GetOperation(operationId)!.Status;
            var stored = DatabaseResetRefetchEventsTests.CountRows(database, "Events");
            var told = sent.Invocations.Any(call =>
                call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
                && Equals(call.Args[0], SignalREvents.EventsCleared));
            var reached = step == ResetStep.CommitFails ? status == OperationStatus.Failed : gate.Reached;
            if (stored > 0) rolledBack++;

            if (!reached)
            {
                wrong.Add($"{step}: the reset never reached this step (it ended {status}), so this order proves nothing");
            }
            else if (stored > 0 && told)
            {
                wrong.Add($"{step}: the reset ended {status} and rolled the delete back, so {stored} event(s) are still "
                    + "stored, yet it sent EventsCleared, so every open Downloads list and dashboard recent list shows "
                    + "its downloads with no event labels until a reload");
            }
            else if (stored == 0 && !told)
            {
                wrong.Add($"{step}: the reset ended {status} with the events deleted but never sent EventsCleared, so "
                    + "every open page keeps listing the deleted events");
            }
        }

        Assert.True(rolledBack > 0, "no order rolled the Events delete back, so this test proves nothing");
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>Where the reset is stopped: a cancel before or after the Events delete or after the commit, or a commit that fails.</summary>
    private enum ResetStep
    {
        CancelBeforeTheEventsDelete,
        CancelAfterTheEventsDelete,
        CommitFails,
        CancelAfterTheCommit
    }

    /// <summary>Cancels the reset at its <see cref="ResetStep"/>, the way a Cancel click lands there.</summary>
    private sealed class ResetStepGate(ResetStep step, CancellationTokenSource cancel) : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool _deleteRan;

        public bool Reached { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData evt, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (step == ResetStep.CancelBeforeTheEventsDelete && DeletesEvents(command)) Cancel();
            return base.NonQueryExecutingAsync(command, evt, result, cancellationToken);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData evt, int result,
            CancellationToken cancellationToken = default)
        {
            if (DeletesEvents(command))
            {
                _deleteRan = true;
                if (step == ResetStep.CancelAfterTheEventsDelete) Cancel();
            }

            return base.NonQueryExecutedAsync(command, evt, result, cancellationToken);
        }

        public Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData evt, CancellationToken cancellationToken = default)
        {
            if (step == ResetStep.CancelAfterTheCommit && _deleteRan && !Reached) Cancel();
            return Task.CompletedTask;
        }

        private static bool DeletesEvents(DbCommand command) =>
            command.CommandText.Contains("DELETE FROM \"Events\"", StringComparison.Ordinal);

        private void Cancel()
        {
            Reached = true;
            cancel.Cancel();
        }
    }
}
