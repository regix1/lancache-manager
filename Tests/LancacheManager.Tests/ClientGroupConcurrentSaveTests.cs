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
            new GroupEditor(firstContext, "Workshop", "10.0.0.2"),
            new GroupEditor(secondContext, "Studio", "10.0.0.3")
        };

        Task<IActionResult> Save(GroupEditor editor) => save == "members"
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

        (GroupEditor Editor, IActionResult Answer)[] answers = await Editor.SaveBothAsync(editors[starter], editors[1 - starter], starterWritesFirst, Save);
        List<GroupEditor> accepted = answers.Where(a => a.Answer is OkObjectResult).Select(a => a.Editor).ToList();
        List<GroupEditor> turnedDown = answers
            .Where(a => a.Answer is ConflictObjectResult { Value: ClientGroupChangedResponse })
            .Select(a => a.Editor)
            .ToList();

        Assert.True(
            accepted.Count == 1 && turnedDown.Count == 1,
            $"Two {save} saves from the same stamp answered {Editor.Describe(answers[0].Answer)} and {Editor.Describe(answers[1].Answer)}; "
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

    /// <summary>
    /// One editor's request: its own context, and the group service with each write held until the
    /// test opens <see cref="Editor.MayWrite"/>.
    /// </summary>
    internal sealed class GroupEditor : Editor
    {
        public GroupEditor(AppDbContext context, string nickname, string address)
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
    }
}
