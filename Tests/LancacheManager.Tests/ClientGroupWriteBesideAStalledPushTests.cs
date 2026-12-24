using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A push to every window waits on every connection's write, so one window that stopped reading holds every client
/// group push until the hub drops it. While the first group write's push is held that way, a second group write (a
/// member save on another group, or a create) must still be stored and answered; once the window is dropped, the held
/// pushes leave in the order the writes were stored.
/// </summary>
public sealed class ClientGroupWriteBesideAStalledPushTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ASecondGroupWriteIsStoredAndAnsweredWhileTheFirstWritesPushIsHeldAsync()
    {
        var wrong = new List<string>();
        foreach (var second in new[] { "member save on another group", "create" })
        {
            await using var database = await TestDatabase.CreateAsync();
            long firstGroupId;
            long otherGroupId;
            await using (var seed = new AppDbContext(database.Options))
            {
                var firstGroup = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
                var otherGroup = new ClientGroup { Nickname = "Studio", UpdatedAtUtc = DateTime.UtcNow };
                seed.ClientGroups.AddRange(firstGroup, otherGroup);
                await seed.SaveChangesAsync();
                firstGroupId = firstGroup.Id;
                otherGroupId = otherGroup.Id;
            }

            var notifier = DispatchProxy.Create<ISignalRNotificationService, HeldNotifications>();
            var held = (HeldNotifications)(object)notifier;
            held.ExpectedMethod = nameof(ISignalRNotificationService.NotifyAllAsync);
            held.HoldsEverySend = true;
            await using var firstContext = new AppDbContext(database.Options);
            await using var secondContext = new AppDbContext(database.Options);

            var firstWrite = Controller(firstContext, notifier).SetMembersAsync(firstGroupId, new SetMembersRequest
            {
                ClientIps = new List<string> { "10.0.0.1" }
            });
            // The write may answer before its push leaves, so the wait is on the push alone.
            await Record.ExceptionAsync(() => held.FirstEntered.Task.WaitAsync(Bound));
            Assert.True(held.FirstEntered.Task.IsCompleted, $"{second}: the first write sent no push, so nothing was held");

            var secondWrite = second == "create"
                ? Controller(secondContext, notifier).CreateAsync(new CreateClientGroupRequest
                {
                    Nickname = "Workshop",
                    InitialIps = new List<string> { "10.0.0.2" }
                })
                : Controller(secondContext, notifier).SetMembersAsync(otherGroupId, new SetMembersRequest
                {
                    ClientIps = new List<string> { "10.0.0.2" }
                });

            // A write answers once it is stored and its push is queued, so it ends without waiting for the held push,
            // unless it waits behind it.
            await Task.WhenAny(secondWrite, Task.Delay(StallWindow));
            var answered = secondWrite.IsCompleted;
            var secondGroupId = await StoredOwnerAsync(database);

            var storedWhileHeld = secondGroupId is not null;

            held.ReleaseHeld();
            await Task.WhenAll(firstWrite, secondWrite).WaitAsync(Bound);
            secondGroupId ??= await StoredOwnerAsync(database);
            var bothOut = DefaultGuestPreferencesTests.WaitForPushes(
                () => held.Delivered.Any(sent => GroupOf(sent) == secondGroupId));
            // True for the first write's push, false for the second's, in the order they left.
            var firstWritePushes = held.Delivered
                .Where(sent => GroupOf(sent) == firstGroupId || GroupOf(sent) == secondGroupId)
                .Select(sent => GroupOf(sent) == firstGroupId)
                .ToList();
            var firstAt = firstWritePushes.IndexOf(true);
            var secondAt = firstWritePushes.IndexOf(false);

            if (!answered || !storedWhileHeld)
            {
                wrong.Add($"{second}: while the first write's push was held the second write answered={answered}, "
                    + $"stored={storedWhileHeld}");
            }
            if (!bothOut || firstAt < 0 || secondAt < firstAt)
            {
                wrong.Add($"{second}: after the window was dropped the pushes left as "
                    + $"[{string.Join(", ", firstWritePushes.Select(first => first ? "first" : "second"))}], "
                    + "not in the order the writes were stored (first, second)");
            }
        }

        Assert.True(wrong.Count == 0,
            "a client group write beside another group write whose push is held: " + string.Join("; ", wrong));
    }

    // The group a ClientGroupUpdated or ClientGroupCreated push names.
    private static long? GroupOf(CapturedEvent sent)
        => sent.EventName is SignalREvents.ClientGroupUpdated or SignalREvents.ClientGroupCreated
            ? (sent.Payload as ClientGroupDto)?.Id
            : null;

    private static async Task<long?> StoredOwnerAsync(TestDatabase database)
    {
        await using var read = new AppDbContext(database.Options);
        return await read.ClientGroupMembers.Where(member => member.ClientIp == "10.0.0.2")
            .Select(member => (long?)member.ClientGroupId).SingleOrDefaultAsync();
    }

    internal static ClientGroupsController Controller(
        AppDbContext context,
        ISignalRNotificationService notifier,
        IDashboardBatchService? batches = null)
        => new(
            new ClientGroupsService(context, NullLogger<ClientGroupsService>.Instance),
            notifier,
            NullLogger<ClientGroupsController>.Instance,
            batches ?? DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());
}
