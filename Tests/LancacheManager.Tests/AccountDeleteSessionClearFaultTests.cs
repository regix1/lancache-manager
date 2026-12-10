using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountDeleteSessionClearFaultTests
{
    [Fact]
    public async Task DeletingEveryAccountWhoseSessionClearIsRefused_KeepsTheDeleteAndTellsThePageAsync()
    {
        await using var scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });

        var account = SignInModeScene.Account(Guid.NewGuid(), "account-0", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(account);
        var (_, session) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), account);

        await TestDatabase.RefuseDeletesAsync(scene.Database.Factory, "UserSessions");

        var deleted = 0;
        Exception? thrown;
        try
        {
            thrown = await Record.ExceptionAsync(async () => deleted = (await scene.Access.DeleteEveryAccountAsync(null, null, scene.App)).Deleted);
        }
        finally
        {
            await using var context = await scene.Database.Factory.CreateDbContextAsync();
            await context.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER IF EXISTS refuse_row_delete ON "UserSessions";
                DROP FUNCTION IF EXISTS refuse_row_delete();
                """);
        }

        Assert.True(
            thrown is null,
            "with the session clear refused, deleting every account threw " + thrown?.GetType().Name
            + ": the accounts were already deleted, so the caller is told the delete failed and the Users page is never told to reload");
        Assert.True(deleted == 1, "expected one deleted account, got " + deleted);
        Assert.Empty((await scene.LeftoverAccountsAsync()).Usernames);
        await using (var read = await scene.Database.Factory.CreateDbContextAsync())
        {
            Assert.True(
                await read.UserSessions.AnyAsync(row => row.Id == session.Id),
                "the account's session row is gone, so its delete was never refused and this test proves nothing");
        }

        var recorded = (RecordingNotificationProxy)(object)scene.App.GetRequiredService<ISignalRNotificationService>();
        Assert.True(
            recorded.Invocations.Any(call =>
                call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)
                && call.Args.Length > 0
                && Equals(call.Args[0], SignalREvents.AccountsChanged)),
            "the Users page was never told the accounts changed");
    }
}
