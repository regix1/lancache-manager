using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The client group saves the server has to turn down with a reason the caller can act on: a save
/// from a copy another person has since changed, for a group stored without a change time, and a
/// nickname another group holds, sent with a space around it.
/// </summary>
public sealed class ClientGroupSaveRefusalTests
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Groups made before v1.10.5 have a creation time and no change time. Both people hold the time
    /// the group was answered with, so the first save lands and the second is told, as for any group.
    /// </summary>
    [Theory]
    [MemberData(nameof(ClientGroupConcurrentSaveTests.SaveOrders), MemberType = typeof(ClientGroupConcurrentSaveTests))]
    public async Task TwoSavesOfAGroupNeverChangedBeforeLandOnlyOnceAsync(string save, int starter, bool starterWritesFirst)
    {
        await using var database = await TestDatabase.CreateAsync();
        long groupId = await StoreGroupAsync(database.Options, "Lab");

        DateTime heldByBoth;
        await using (var reading = new AppDbContext(database.Options))
        {
            var service = new ClientGroupsService(reading, NullLogger<ClientGroupsService>.Instance);
            ClientGroupDto answered = (await service.GetByIdAsync(groupId))!.ToDto();
            heldByBoth = answered.UpdatedAtUtc ?? answered.CreatedAtUtc;
        }

        await using var firstContext = new AppDbContext(database.Options);
        await using var secondContext = new AppDbContext(database.Options);
        var editors = new[]
        {
            new ClientGroupConcurrentSaveTests.GroupEditor(firstContext, "Workshop", "10.0.0.2"),
            new ClientGroupConcurrentSaveTests.GroupEditor(secondContext, "Studio", "10.0.0.3")
        };

        Task<IActionResult> Save(ClientGroupConcurrentSaveTests.GroupEditor editor) => save == "members"
            ? editor.Controller.SetMembersAsync(groupId, new SetMembersRequest
            {
                ClientIps = new List<string> { editor.Address },
                ExpectedUpdatedAtUtc = heldByBoth
            })
            : editor.Controller.UpdateAsync(groupId, new UpdateClientGroupRequest
            {
                Nickname = editor.Nickname,
                SeparateMemberRows = false,
                ExpectedUpdatedAtUtc = heldByBoth
            });

        (ClientGroupConcurrentSaveTests.GroupEditor Editor, IActionResult Answer)[] answers =
            await Editor.SaveBothAsync(editors[starter], editors[1 - starter], starterWritesFirst, Save);

        Assert.True(
            answers.Count(a => a.Answer is OkObjectResult) == 1
            && answers.Count(a => a.Answer is ConflictObjectResult { Value: ClientGroupChangedResponse }) == 1,
            $"Two {save} saves of a group with no change time answered {Editor.Describe(answers[0].Answer)} and "
            + $"{Editor.Describe(answers[1].Answer)}; expected one 200 and one 409, so the first person's change is "
            + "stored and the second person is told about it.");

        ClientGroupConcurrentSaveTests.GroupEditor accepted = answers.Single(a => a.Answer is OkObjectResult).Editor;
        await using var stored = new AppDbContext(database.Options);
        ClientGroup group = await stored.ClientGroups.Include(g => g.Members).SingleAsync(g => g.Id == groupId);
        Assert.Equal(
            save == "members" ? accepted.Address : accepted.Nickname,
            save == "members" ? Assert.Single(group.Members).ClientIp : group.Nickname);
    }

    [Theory]
    [InlineData("create", "LAN ")]
    [InlineData("create", " LAN")]
    [InlineData("update", "LAN ")]
    [InlineData("update", " LAN")]
    public async Task ATakenNicknameWithASpaceAroundItIsNamedAsTakenAsync(string save, string nickname)
    {
        await using var database = await TestDatabase.CreateAsync();
        await StoreGroupAsync(database.Options, "LAN");
        long otherId = await StoreGroupAsync(database.Options, "Desk");

        await using var context = new AppDbContext(database.Options);
        var editor = new ClientGroupConcurrentSaveTests.GroupEditor(context, nickname, "10.0.0.9");
        // Nobody else saves here, so the write is not held.
        editor.MayWrite.TrySetResult();

        Exception? thrown = await Record.ExceptionAsync(() => save == "create"
            ? editor.Controller.CreateAsync(new CreateClientGroupRequest { Nickname = nickname })
            : editor.Controller.UpdateAsync(otherId, new UpdateClientGroupRequest
            {
                Nickname = nickname,
                SeparateMemberRows = false
            }));

        Assert.NotNull(thrown);
        ErrorStageKeyResponseTests.Refusal reply = await ErrorStageKeyResponseTests.RunMiddlewareAsync(thrown);
        Assert.True(
            reply is { StatusCode: 400, StageKey: "errors.clientGroups.nicknameTaken" },
            $"The {save} with the taken nickname \"{nickname}\" answered {reply.StatusCode} {reply.Body}; "
            + "expected 400 naming the nickname as taken.");

        await using var stored = new AppDbContext(database.Options);
        Assert.Equal(
            new[] { "Desk", "LAN" },
            await stored.ClientGroups.OrderBy(g => g.Nickname).Select(g => g.Nickname).ToArrayAsync());
    }

    /// <summary>
    /// The database stops answering when the new group's addresses are written, so nothing can be taken back
    /// afterwards. The name must not stay taken: once the database answers again, the same save goes through.
    /// </summary>
    [Fact]
    public async Task ACreateTheDatabaseFailsDuringLeavesNoNameAndGoesThroughTheNextTimeAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        bool databaseDown = false;
        var commands = new RecordingCommandInterceptor
        {
            OnExecuting = command =>
            {
                databaseDown |= command.CommandText.Contains("INSERT INTO \"ClientGroupMembers\"", StringComparison.Ordinal);
                if (databaseDown)
                {
                    throw new IOException("Injected database failure");
                }
            }
        };
        DbContextOptions<AppDbContext> failing = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(commands)
            .Options;
        var request = new CreateClientGroupRequest
        {
            Nickname = "Lab",
            InitialIps = new List<string> { "10.0.0.1", "10.0.0.2" }
        };

        await using (var context = new AppDbContext(failing))
        {
            var editor = new ClientGroupConcurrentSaveTests.GroupEditor(context, "Lab", "10.0.0.1");
            // Nobody else saves here, so the write is not held.
            editor.MayWrite.TrySetResult();
            Assert.NotNull(await Record.ExceptionAsync(() => editor.Controller.CreateAsync(request)));
        }

        Assert.True(databaseDown, "the addresses were never written, so this case proves nothing");
        await using (var stored = new AppDbContext(database.Options))
        {
            Assert.Empty(await stored.ClientGroups.Select(g => g.Nickname).ToListAsync());
        }

        await using var working = new AppDbContext(database.Options);
        var again = new ClientGroupConcurrentSaveTests.GroupEditor(working, "Lab", "10.0.0.1");
        again.MayWrite.TrySetResult();
        CreatedResult created = Assert.IsType<CreatedResult>(await again.Controller.CreateAsync(request));
        CreateClientGroupResponse response = Assert.IsType<CreateClientGroupResponse>(created.Value);
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, response.MemberIps);
        Assert.Empty(response.RejectedIps);
    }

    /// <summary>Stores a group the way versions before v1.10.5 did: created, never stamped as changed.</summary>
    private static async Task<long> StoreGroupAsync(DbContextOptions<AppDbContext> options, string nickname)
    {
        await using var context = new AppDbContext(options);
        var group = new ClientGroup { Nickname = nickname, CreatedAtUtc = CreatedAt };
        context.ClientGroups.Add(group);
        await context.SaveChangesAsync();
        return group.Id;
    }
}
