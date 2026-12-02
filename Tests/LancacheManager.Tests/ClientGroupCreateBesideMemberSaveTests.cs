using System.Data.Common;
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
/// A client group create that asks for an address, and a member save that adds the same address to another group,
/// arrive together. Each request checks that no other group owns the address before it saves, so each is held between
/// that check and its save behind a gate the test opens, and either may check first. Both must answer, the address must
/// end on one group, and the create must not leave its group saved without the address it reported.
/// </summary>
public sealed class ClientGroupCreateBesideMemberSaveTests
{
    private const string Address = "10.0.0.7";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckWindow = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ACreateAndAMemberSaveTakingTheSameAddressBothAnswerAndAgreeOnItsOwnerAsync()
    {
        var wrong = new List<string>();
        foreach (var createChecksFirst in new[] { true, false })
        {
            var label = createChecksFirst ? "create checks first" : "member save checks first";
            await using var database = await TestDatabase.CreateAsync();
            long otherGroupId;
            await using (var seed = new AppDbContext(database.Options))
            {
                var group = new ClientGroup { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
                seed.ClientGroups.Add(group);
                await seed.SaveChangesAsync();
                otherGroupId = group.Id;
            }

            var createGate = new OwnerCheckGate();
            var saveGate = new OwnerCheckGate();
            await using var createContext = new AppDbContext(Gated(database.Options, createGate));
            await using var saveContext = new AppDbContext(Gated(database.Options, saveGate));

            Func<Task<IActionResult>> create = () => Controller(createContext).CreateAsync(new CreateClientGroupRequest
            {
                Nickname = "Workshop",
                InitialIps = new List<string> { Address }
            });
            Func<Task<IActionResult>> save = () => Controller(saveContext).SetMembersAsync(otherGroupId, new SetMembersRequest
            {
                ClientIps = new List<string> { Address }
            });

            var (firstGate, secondGate) = createChecksFirst ? (createGate, saveGate) : (saveGate, createGate);
            var first = AnswerAsync(createChecksFirst ? create : save);
            await Task.WhenAny(firstGate.Checked.Task, first).WaitAsync(Bound);
            Assert.True(firstGate.Checked.Task.IsCompleted, $"{label}: the first request never checked the address's owner");

            // A request kept out while the first is between its check and its save does not reach its own check.
            var second = AnswerAsync(createChecksFirst ? save : create);
            await Task.WhenAny(secondGate.Checked.Task, second, Task.Delay(CheckWindow));

            firstGate.MaySave.TrySetResult();
            var firstAnswer = await first.WaitAsync(Bound);
            secondGate.MaySave.TrySetResult();
            var secondAnswer = await second.WaitAsync(Bound);
            var (createAnswer, saveAnswer) = createChecksFirst ? (firstAnswer, secondAnswer) : (secondAnswer, firstAnswer);

            await using var read = new AppDbContext(database.Options);
            var owners = await read.ClientGroupMembers.Where(m => m.ClientIp == Address)
                .Select(m => m.ClientGroupId).ToListAsync();
            var created = await read.ClientGroups.Include(g => g.Members).SingleOrDefaultAsync(g => g.Nickname == "Workshop");

            var faults = new List<string>();
            if (createAnswer.Error is not null)
            {
                faults.Add($"the create failed with {createAnswer.Error.GetType().Name}");
            }
            if (saveAnswer.Error is not null)
            {
                faults.Add($"the member save failed with {saveAnswer.Error.GetType().Name}");
            }
            if (owners.Count != 1)
            {
                faults.Add($"the address is on {owners.Count} groups");
            }
            if (created is { Members.Count: 0 })
            {
                faults.Add("the new group is saved with no members");
            }
            if (faults.Count > 0)
            {
                wrong.Add($"{label}: " + string.Join(", ", faults));
            }
        }

        Assert.True(wrong.Count == 0,
            "a client group create beside a member save of the same address: " + string.Join("; ", wrong));
    }

    private static async Task<(IActionResult? Result, Exception? Error)> AnswerAsync(Func<Task<IActionResult>> request)
    {
        try
        {
            return (await request(), null);
        }
        catch (DbUpdateException error)
        {
            return (null, error);
        }
    }

    private static DbContextOptions<AppDbContext> Gated(DbContextOptions<AppDbContext> options, OwnerCheckGate gate)
        => new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(new CleanupCommandGate
        {
            ReaderFinished = async (command, token) =>
            {
                if (IsOwnerCheck(command) && gate.Checked.TrySetResult())
                {
                    await gate.MaySave.Task.WaitAsync(token);
                }
            }
        }).Options;

    // The read of which other groups already hold the addresses being added (ClientGroupsService.SetMembersAsync).
    private static bool IsOwnerCheck(DbCommand command)
        => command.CommandText.Contains("FROM \"ClientGroupMembers\"", StringComparison.Ordinal)
            && command.CommandText.Contains("\"ClientGroupId\" <>", StringComparison.Ordinal);

    private static ClientGroupsController Controller(AppDbContext context)
        => new(
            new ClientGroupsService(context, NullLogger<ClientGroupsService>.Instance),
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            NullLogger<ClientGroupsController>.Instance,
            DispatchProxy.Create<IDashboardBatchService, NullReturningProxy>());

    private sealed class OwnerCheckGate
    {
        public TaskCompletionSource Checked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource MaySave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
