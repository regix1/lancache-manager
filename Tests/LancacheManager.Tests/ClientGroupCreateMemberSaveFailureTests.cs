using System.Data.Common;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A client group create saves the group and then its initial addresses. When the address save fails, the create
/// answers with an error, so the person still has nothing: no group must be left stored without the addresses they
/// asked for, and sending the same create again must make the group rather than be turned down for its nickname.
/// </summary>
public sealed class ClientGroupCreateMemberSaveFailureTests
{
    private const string Nickname = "Workshop";
    private const string Address = "10.0.0.3";

    [Fact]
    public async Task ACreateWhoseAddressSaveFailsLeavesNoGroupAndCanBeSentAgainAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();

        // Every write of a member row on the first request's connection fails as the database would.
        int failedSaves = 0;
        Task FailMemberInsert(DbCommand command, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("INSERT INTO \"ClientGroupMembers\"", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref failedSaves);
                throw new PostgresException("storage failed", "ERROR", "ERROR", "XX000");
            }

            return Task.CompletedTask;
        }

        DbContextOptions<AppDbContext> failing = new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new CleanupCommandGate { ReaderStarting = FailMemberInsert, NonQueryStarting = FailMemberInsert })
            .Options;

        Exception? firstError;
        await using (AppDbContext context = new(failing))
        {
            firstError = await Record.ExceptionAsync(() => ClientGroupCreateBesideMemberSaveTests.Controller(context).CreateAsync(Request()));
        }

        Assert.True(failedSaves > 0, "the create never tried to save its addresses, so no save failed");

        List<string> wrong = new();
        await using (AppDbContext read = new(database.Options))
        {
            ClientGroup? kept = await read.ClientGroups.AsNoTracking().Include(group => group.Members)
                .SingleOrDefaultAsync(group => group.Nickname == Nickname);
            if (kept is not null && !kept.Members.Any(member => member.ClientIp == Address))
            {
                string answer = firstError is null ? "the request answered" : $"the request ended with {firstError.GetType().Name}";
                wrong.Add($"after the address save failed ({answer}) the group is stored with {kept.Members.Count} addresses");
            }
        }

        IActionResult? retried = null;
        Exception? retryError;
        await using (AppDbContext context = new(database.Options))
        {
            retryError = await Record.ExceptionAsync(async () => retried = await ClientGroupCreateBesideMemberSaveTests.Controller(context).CreateAsync(Request()));
        }

        if (retryError is not null)
        {
            wrong.Add($"sending the create again ended with {retryError.GetType().Name}: {retryError.Message}");
        }
        else if (retried is not CreatedResult)
        {
            wrong.Add($"sending the create again answered {retried?.GetType().Name ?? "nothing"} instead of Created");
        }

        Assert.True(wrong.Count == 0, "a client group create whose address save failed: " + string.Join("; ", wrong));
    }

    private static CreateClientGroupRequest Request() => new()
    {
        Nickname = Nickname,
        InitialIps = new List<string> { Address }
    };
}
