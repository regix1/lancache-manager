using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two editors open the same client group and save from the same stamp. Only one of them may land:
/// the other has to be told the group moved on (409 with the group as it now stands), or the second
/// save replaces the first editor's change behind a 200 that reads as a success.
///
/// Each editor's write is held behind a gate the test opens, so every order of the two saves runs:
/// either editor may start first, and when both are held at their writes either one may write first.
/// Real PostgreSQL, as in <see cref="ClientGroupMembershipTests"/>, since each editor reads and writes
/// through its own context the way two requests do.
/// </summary>
public sealed class ClientGroupConcurrentSaveTests
{
    private static readonly DateTime StampBothEditorsRead = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string, int, bool> SaveOrders()
    {
        var orders = new TheoryData<string, int, bool>();
        foreach (var save in new[] { "members", "fields" })
        {
            foreach (var starter in new[] { 0, 1 })
            {
                foreach (var starterWritesFirst in new[] { true, false })
                {
                    orders.Add(save, starter, starterWritesFirst);
                }
            }
        }

        return orders;
    }

    [Theory]
    [MemberData(nameof(SaveOrders))]
    public async Task TwoSavesFromTheSameStampLandOnlyOnceAsync(string save, int starter, bool starterWritesFirst)
    {
        await using var database = await TestDatabase.CreateAsync();
        var options = database.Options;

        long groupId;
        await using (var seed = new AppDbContext(options))
        {
            var group = new ClientGroup
            {
                Nickname = "Lab",
                UpdatedAtUtc = StampBothEditorsRead,
                Members = { new ClientGroupMember { ClientIp = "10.0.0.1" } }
            };
            seed.ClientGroups.Add(group);
            await seed.SaveChangesAsync();
            groupId = group.Id;
        }

        await using var firstContext = new AppDbContext(options);
        await using var secondContext = new AppDbContext(options);
        var editors = new[]
        {
            new Editor(firstContext, "Workshop", "10.0.0.2"),
            new Editor(secondContext, "Studio", "10.0.0.3")
        };

        Task<IActionResult> Save(Editor editor) => save == "members"
            ? editor.Controller.SetMembersAsync(groupId, new SetMembersRequest
            {
                ClientIps = new List<string> { editor.Address },
                ExpectedUpdatedAtUtc = StampBothEditorsRead
            })
            : editor.Controller.UpdateAsync(groupId, new UpdateClientGroupRequest
            {
                Nickname = editor.Nickname,
                SeparateMemberRows = false,
                ExpectedUpdatedAtUtc = StampBothEditorsRead
            });

        var starting = editors[starter];
        var other = editors[1 - starter];

        // The first editor reads the group and stops at its write.
        starting.Save = Save(starting);
        await Task.WhenAny(starting.AtWrite.Task, starting.Save);

        // The other editor starts while the first is held. Its read runs at once only when nothing
        // keeps it out while the first editor is between its read and its write.
        other.Save = Save(other);
        var bothRead = other.Read.Task.IsCompleted;
        if (bothRead)
        {
            await Task.WhenAny(other.AtWrite.Task, other.Save);
        }

        var (writesFirst, writesSecond) = starterWritesFirst || !bothRead
            ? (starting, other)
            : (other, starting);

        writesFirst.MayWrite.TrySetResult();
        var firstAnswer = await writesFirst.Save;
        writesSecond.MayWrite.TrySetResult();
        var secondAnswer = await writesSecond.Save;

        var answers = new[] { (writesFirst, firstAnswer), (writesSecond, secondAnswer) };
        var accepted = answers.Where(a => a.Item2 is OkObjectResult).Select(a => a.Item1).ToList();
        var turnedDown = answers
            .Where(a => a.Item2 is ConflictObjectResult { Value: ClientGroupChangedResponse })
            .Select(a => a.Item1)
            .ToList();

        Assert.True(
            accepted.Count == 1 && turnedDown.Count == 1,
            $"Two {save} saves from the same stamp answered {Describe(firstAnswer)} and {Describe(secondAnswer)}; "
            + "expected one 200 and one 409, so the editor that saved second is told the group moved on "
            + "instead of overwriting the first editor's change.");

        await using var assert = new AppDbContext(options);
        if (save == "members")
        {
            Assert.Equal(
                new[] { accepted[0].Address },
                await assert.ClientGroupMembers.Where(m => m.ClientGroupId == groupId)
                    .Select(m => m.ClientIp).ToListAsync());
        }
        else
        {
            Assert.Equal(
                accepted[0].Nickname,
                (await assert.ClientGroups.SingleAsync(g => g.Id == groupId)).Nickname);
        }
    }

    private static string Describe(IActionResult answer)
        => answer is ObjectResult { StatusCode: { } status } ? status.ToString() : answer.GetType().Name;

    /// <summary>
    /// One editor's request: its own context, and the group service with each write held until the
    /// test opens <see cref="MayWrite"/>.
    /// </summary>
    private sealed class Editor
    {
        public Editor(AppDbContext context, string nickname, string address)
        {
            Nickname = nickname;
            Address = address;

            var service = new ClientGroupsService(context, NullLogger<ClientGroupsService>.Instance);
            var held = CacheScanGateHarness.CreateProxy<IClientGroupsService>((method, args) => method.Name switch
            {
                nameof(IClientGroupsService.GetByIdAsync) => Reading(method, service, args),
                nameof(IClientGroupsService.SetMembersAsync) => HeldAsync(() => (Task<List<string>>)method.Invoke(service, args)!),
                nameof(IClientGroupsService.UpdateAsync) => HeldAsync(() => (Task<ClientGroup>)method.Invoke(service, args)!),
                _ => method.Invoke(service, args)
            });

            Controller = new ClientGroupsController(
                held,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                NullLogger<ClientGroupsController>.Instance,
                DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());
        }

        public string Nickname { get; }

        public string Address { get; }

        public ClientGroupsController Controller { get; }

        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AtWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource MayWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IActionResult> Save { get; set; } = Task.FromResult<IActionResult>(new EmptyResult());

        private object? Reading(MethodInfo method, ClientGroupsService service, object?[]? args)
        {
            Read.TrySetResult();
            return method.Invoke(service, args);
        }

        private async Task<T> HeldAsync<T>(Func<Task<T>> write)
        {
            AtWrite.TrySetResult();
            await MayWrite.Task;
            return await write();
        }
    }
}
