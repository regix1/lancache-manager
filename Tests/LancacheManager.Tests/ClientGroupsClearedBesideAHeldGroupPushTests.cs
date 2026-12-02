using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Every open window keeps its client group list from the group pushes it receives: a create or an update adds the
/// group, a delete removes it, and <c>ClientGroupsCleared</c> empties the list. A window that stopped reading holds
/// a group push on the wire, and a later group write's push waits behind it. A database reset that clears the groups
/// beside that held push, before or after the later write, must still leave every window listing exactly the groups
/// the server holds once the held push is out.
/// </summary>
[Collection(nameof(DatabaseResetCollection))]
public sealed class ClientGroupsClearedBesideAHeldGroupPushTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> _groupEvents =
    [
        SignalREvents.ClientGroupCreated, SignalREvents.ClientGroupUpdated,
        SignalREvents.ClientGroupDeleted, SignalREvents.ClientGroupsCleared
    ];

    [Fact]
    public async Task AResetBesideAHeldGroupPushLeavesEveryWindowListingTheStoredGroupsAsync()
    {
        var wrong = new List<string>();
        foreach (var resetFirst in new[] { false, true })
        {
            var order = resetFirst ? "reset, then a group create" : "a group create, then reset";
            if (await ListedGroupsProblemAsync(resetFirst) is { } problem)
            {
                wrong.Add($"{order}: {problem}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task<string?> ListedGroupsProblemAsync(bool resetFirst)
    {
        await using var database = await TestDatabase.CreateAsync();
        var shownBefore = new List<long>();
        long heldGroupId;
        await using (var seed = new AppDbContext(database.Options))
        {
            var held = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
            var other = new ClientGroup { Nickname = "Studio", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.AddRange(held, other);
            await seed.SaveChangesAsync();
            heldGroupId = held.Id;
            shownBefore.AddRange([held.Id, other.Id]);
        }

        // What the windows that keep reading receive, in the order it reaches them. The first group push is also
        // held by one window that stopped reading, so its send does not end until that window is dropped.
        var received = new List<(string Name, object? Payload)>();
        var stalledWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGroupPushSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = CacheDashboardRefreshTests.HubSending((name, body) =>
        {
            lock (received)
            {
                received.Add((name, body));
            }

            return _groupEvents.Contains(name) && firstGroupPushSent.TrySetResult()
                ? stalledWindow.Task
                : Task.CompletedTask;
        });
        await using var notifierApp = new ServiceCollection()
            .AddSingleton(DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>())
            .BuildServiceProvider();
        var notifier = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            notifierApp);

        await using var heldContext = new AppDbContext(database.Options);
        await using var createContext = new AppDbContext(database.Options);
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(database, serviceContext, app, notifier);
        Task? reset = null;
        try
        {
            var heldSave = await ClientGroupWriteBesideAStalledPushTests.Controller(heldContext, notifier)
                .SetMembersAsync(heldGroupId, new SetMembersRequest { ClientIps = ["10.0.0.1"] })
                .WaitAsync(Bound);
            if (!ClientGroupWriteDashboardExpiryTests.Succeeded(heldSave))
            {
                return $"the first member save was answered {heldSave.GetType().Name}, so this order proves nothing";
            }

            // A write may answer before its push leaves, so the wait is on the push alone.
            await Record.ExceptionAsync(() => firstGroupPushSent.Task.WaitAsync(Bound));
            if (!firstGroupPushSent.Task.IsCompleted)
            {
                return "the first member save sent no push, so nothing was held";
            }

            if (resetFirst)
            {
                var started = StartReset();
                reset = started;
                // A reset that sends its clear in turn with the group pushes may wait behind the held one.
                DefaultGuestPreferencesTests.WaitForPushes(() => started.IsCompleted);
            }

            var created = await ClientGroupWriteBesideAStalledPushTests.Controller(createContext, notifier)
                .CreateAsync(new CreateClientGroupRequest { Nickname = "Workshop", InitialIps = ["10.0.0.2"] })
                .WaitAsync(Bound);
            if (!ClientGroupWriteDashboardExpiryTests.Succeeded(created))
            {
                return $"the create was answered {created.GetType().Name}, so this order proves nothing";
            }

            if (!resetFirst)
            {
                var started = StartReset();
                reset = started;
                DefaultGuestPreferencesTests.WaitForPushes(() => started.IsCompleted);
            }
        }
        finally
        {
            // The window that stopped reading is dropped.
            stalledWindow.TrySetResult();
            if (reset is not null)
            {
                await Record.ExceptionAsync(() => reset.WaitAsync(Bound));
            }
        }

        if (tracker.GetOperation(operationId)?.Status != OperationStatus.Completed)
        {
            return $"the reset ended {tracker.GetOperation(operationId)?.Status}, so this order proves nothing";
        }

        // The held push, the create's push and the clear all reach the windows.
        var allOut = DefaultGuestPreferencesTests.WaitForPushes(() =>
        {
            lock (received)
            {
                return received.Count(sent => _groupEvents.Contains(sent.Name)) >= 3;
            }
        });

        List<(string Name, object? Payload)> pushes;
        lock (received)
        {
            pushes = received.Where(sent => _groupEvents.Contains(sent.Name)).ToList();
        }

        var listed = shownBefore.ToHashSet();
        foreach (var (name, body) in pushes)
        {
            switch (name)
            {
                case SignalREvents.ClientGroupCreated or SignalREvents.ClientGroupUpdated:
                    listed.Add(Assert.IsType<ClientGroupDto>(body).Id);
                    break;
                case SignalREvents.ClientGroupDeleted:
                    listed.Remove(Assert.IsType<long>(body));
                    break;
                default:
                    listed.Clear();
                    break;
            }
        }

        await using var read = new AppDbContext(database.Options);
        var stored = await read.ClientGroups.AsNoTracking().Select(group => group.Id).ToListAsync();
        var sequence = string.Join(", ", pushes.Select(sent => sent.Name));
        if (!allOut)
        {
            return $"the windows received only [{sequence}] after the stalled window was dropped";
        }

        return listed.SetEquals(stored)
            ? null
            : $"the windows received [{sequence}] and list group(s) [{string.Join(", ", listed.Order())}], "
                + $"while the server holds [{string.Join(", ", stored.Order())}], so every window shows a group "
                + "the server no longer holds until a reload";

        // The reset clears the client groups; its own sends run on the notifier above.
        Task StartReset() => DatabaseResetSessionsClearedTests.RunResetAsync(
            service, operationId, ["ClientGroups"], CancellationToken.None);
    }
}
