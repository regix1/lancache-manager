using System.Data.Common;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// A client group create and a member save each send several database commands, and the browser can go away at any
/// of them. Wherever it goes, the write must not be left half done: a new group that is stored holds the address it
/// was created with and was announced to other pages, a create whose addresses were all taken leaves no group, and a
/// member save that is stored was announced. The browser goes away before the request, then at the start of each
/// command the request sends.
/// </summary>
public sealed class ClientGroupWriteAfterDisconnectTests
{
    private const string Create = "create";
    private const string CreateOfTakenAddress = "create asking only for an address another group holds";
    private const string MemberSave = "member save";
    private const string TakenAddress = "10.0.0.9";
    private const string FreeAddress = "10.0.0.3";

    [Fact]
    public async Task AClientGroupWriteIsNotLeftHalfDoneWhereverTheBrowserGoesAwayAsync()
    {
        List<string> wrong = new();
        int asked = 0;
        foreach (string write in new[] { Create, CreateOfTakenAddress, MemberSave })
        {
            (int commands, string? undisturbed) = await WriteAsync(write, goneAtCommand: int.MaxValue);
            if (undisturbed is not null)
            {
                wrong.Add($"{write} with the browser still there: {undisturbed}");
            }

            for (int goneAt = 0; goneAt <= commands; goneAt++)
            {
                asked++;
                (_, string? problem) = await WriteAsync(write, goneAt);
                if (problem is not null)
                {
                    wrong.Add($"{write}, browser gone at command {goneAt} of {commands}: {problem}");
                }
            }
        }

        Assert.True(asked > 0, "no client group write was asked");
        Assert.True(wrong.Count == 0,
            "a client group write whose browser went away partway: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// Calls one action as ASP.NET does: every token parameter the action declares is bound to the request token, and
    /// every other parameter to the value named here or its default, so the call compiles and runs whichever actions
    /// take the token.
    /// </summary>
    internal static Task AskAsync(
        ControllerBase controller,
        string action,
        IReadOnlyDictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        controller.HttpContext.RequestAborted = cancellationToken;
        return CacheControllerCancelTests.CallBindingTokenAsync(controller, action, values, cancellationToken);
    }

    // goneAtCommand 0 ends the request before it starts; n ends it as its nth database command starts.
    private static async Task<(int Commands, string? Problem)> WriteAsync(string write, int goneAtCommand)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        long labId;
        await using (AppDbContext seed = new(database.Options))
        {
            ClientGroup seeded = new() { Nickname = "Lab", UpdatedAtUtc = DateTime.UtcNow };
            seed.ClientGroups.Add(seeded);
            await seed.SaveChangesAsync();
            seed.ClientGroupMembers.Add(new ClientGroupMember
            {
                ClientGroupId = seeded.Id,
                ClientIp = TakenAddress,
                AddedAtUtc = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
            labId = seeded.Id;
        }

        using CancellationTokenSource request = new();
        if (goneAtCommand == 0)
        {
            await request.CancelAsync();
        }

        int started = 0;
        Task CountAndEnd(DbCommand command, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref started) == goneAtCommand)
            {
                request.Cancel();
            }

            return Task.CompletedTask;
        }

        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate { ReaderStarting = CountAndEnd, NonQueryStarting = CountAndEnd })
            .Options;
        await using AppDbContext context = new(options);
        ISignalRNotificationService notifier = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
        RecordingNotifications sent = (RecordingNotifications)(object)notifier;
        ClientGroupsController controller = ClientGroupWriteBesideAStalledPushTests.Controller(context, notifier);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        Task asked = write == MemberSave
            ? AskAsync(controller, nameof(ClientGroupsController.SetMembersAsync), new Dictionary<string, object?>
            {
                ["id"] = labId,
                ["request"] = new SetMembersRequest { ClientIps = new List<string> { TakenAddress, FreeAddress } }
            }, request.Token)
            : AskAsync(controller, nameof(ClientGroupsController.CreateAsync), new Dictionary<string, object?>
            {
                ["request"] = new CreateClientGroupRequest
                {
                    Nickname = "Workshop",
                    InitialIps = new List<string> { write == Create ? FreeAddress : TakenAddress }
                }
            }, request.Token);
        Exception? ended = await Record.ExceptionAsync(() => asked);

        await using AppDbContext read = new(database.Options);
        List<ClientGroup> groups = await read.ClientGroups.AsNoTracking().Include(group => group.Members).ToListAsync();
        ClientGroup lab = groups.Single(group => group.Id == labId);
        ClientGroup? created = groups.SingleOrDefault(group => group.Id != labId);
        string answer = ended is null ? "the request answered" : $"the request ended with {ended.GetType().Name}";

        string? problem = null;
        if (write == Create && created is not null)
        {
            if (!created.Members.Any(member => member.ClientIp == FreeAddress))
            {
                problem = $"the new group is stored without the address it was created with ({answer})";
            }
            else if (!Announced(sent, SignalREvents.ClientGroupCreated, created.Id))
            {
                problem = $"the new group is stored but no page was told about it ({answer})";
            }
        }
        else if (write == CreateOfTakenAddress && created is not null)
        {
            problem = $"a group none of whose addresses could be taken is kept with {created.Members.Count} members ({answer})";
        }
        else if (write == MemberSave
            && lab.Members.Any(member => member.ClientIp == FreeAddress)
            && !Announced(sent, SignalREvents.ClientGroupUpdated, labId))
        {
            problem = $"the new address is stored on the group but no page was told about it ({answer})";
        }

        return (started, problem);
    }

    private static bool Announced(RecordingNotifications sent, string eventName, long groupId)
        => sent.Events.Any(push => push.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
            && push.EventName == eventName && push.Payload as long? == groupId);
}
