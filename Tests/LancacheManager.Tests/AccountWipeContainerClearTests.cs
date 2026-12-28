using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountWipeContainerClearTests
{
    [Fact]
    public async Task WipingAccounts_WhenDatabaseFailsAfterDeleteSaves_SignsContainersOutAndClearsMarksAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        int databaseDown = 0;
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = (command, _) =>
            {
                if (Volatile.Read(ref databaseDown) != 0)
                {
                    throw new InvalidOperationException("simulated database outage after delete");
                }
                return Task.CompletedTask;
            },
            ReaderStarting = (command, _) =>
            {
                if (Volatile.Read(ref databaseDown) != 0)
                {
                    throw new InvalidOperationException("simulated database outage after delete");
                }
                return Task.CompletedTask;
            },
            NonQueryFinished = (command, _) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    Volatile.Write(ref databaseDown, 1);
                }
                return Task.CompletedTask;
            },
            ReaderFinished = (command, _) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    Volatile.Write(ref databaseDown, 1);
                }
                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(installation.Database.ConnectionString)
            .AddInterceptors(gate)
            .Options;
        var interceptedContexts = new TestDbContextFactory(interceptedOptions);
        var interceptedAccess = new AccessService(
            installation.State,
            installation.App.GetRequiredService<IConfiguration>(),
            interceptedContexts);

        using PrefillContainerOrchestrationTests orchestration = new();
        using AccountWipeClearsGameLoginsTests.DaemonSet daemons =
            AccountWipeClearsGameLoginsTests.CreateSignedInDaemons(installation.Database.Factory, orchestration);

        AccountsController controller = installation.Controller<AccountsController>(
            ownerSession,
            interceptedContexts,
            interceptedAccess);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => controller.WipeAccountsAsync());

        Assert.Equal("simulated database outage after delete", failure.Message);
        Assert.Equal(1, Volatile.Read(ref databaseDown));
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Epic));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Xbox));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Epic));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Xbox));
    }

    [Fact]
    public async Task WipingAccounts_WhenStartWorkRunsDuringHeldDeleteThatFails_LeavesContainersSignedInAndClearsMarksAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        var deleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new CleanupCommandGate
        {
            NonQueryStarting = async (command, cancellationToken) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    deleteEntered.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await releaseDelete.Task.WaitAsync(cancellationToken);
                    throw new InvalidOperationException("simulated delete failure");
                }
            },
            ReaderStarting = async (command, cancellationToken) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    deleteEntered.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await releaseDelete.Task.WaitAsync(cancellationToken);
                    throw new InvalidOperationException("simulated delete failure");
                }
            }
        };

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(installation.Database.ConnectionString)
            .AddInterceptors(gate)
            .Options;
        var interceptedContexts = new TestDbContextFactory(interceptedOptions);
        var interceptedAccess = new AccessService(
            installation.State,
            installation.App.GetRequiredService<IConfiguration>(),
            interceptedContexts);

        using PrefillContainerOrchestrationTests orchestration = new();
        using AccountWipeClearsGameLoginsTests.DaemonSet daemons =
            AccountWipeClearsGameLoginsTests.CreateSignedInDaemons(
                installation.Database.Factory,
                orchestration,
                dockerAvailable: false);

        PrefillPlatform[] platforms = [PrefillPlatform.Steam, PrefillPlatform.Epic, PrefillPlatform.Xbox];
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.All(platforms, platform => Assert.False(daemons.IsLoginClearOwed(platform)));

        AccountsController controller = installation.Controller<AccountsController>(
            ownerSession,
            interceptedContexts,
            interceptedAccess);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        Task wipeTask = controller.WipeAccountsAsync();
        await deleteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        foreach (PrefillPlatform platform in platforms)
        {
            daemons.Gateway(platform).HoldGetVersion = false;
        }
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        releaseDelete.TrySetResult();
        DbUpdateException failure = await Assert.ThrowsAsync<DbUpdateException>(() => wipeTask);
        Assert.Equal("simulated delete failure", failure.InnerException?.Message);

        Assert.Equal(2, (await installation.LeftoverAccountsAsync()).Usernames.Count);
        foreach (PrefillPlatform platform in platforms)
        {
            string containerId = $"{platform.ToString().ToLowerInvariant()}-container";
            Assert.Equal(0, daemons.LogoutCount(platform));
            Assert.True(daemons.Gateway(platform).ContainsContainer(containerId));
            Assert.False(daemons.IsLoginClearOwed(platform));
        }
        Assert.Equal(0, daemons.DestructiveCallCount);
    }
}
