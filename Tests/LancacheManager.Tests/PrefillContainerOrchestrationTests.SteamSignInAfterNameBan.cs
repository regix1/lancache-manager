using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A Steam name banned while another person with that name is still at the password or Steam Guard step must end
    // once that sign-in finishes, while a person signed in with another name keeps running.
    [Theory]
    [InlineData(DaemonAuthState.PasswordRequired)]
    [InlineData(DaemonAuthState.SteamGuardRequired)]
    [InlineData(DaemonAuthState.TwoFactorRequired)]
    public async Task ASteamNameBanEndsASignInThatFinishesLaterAsync(DaemonAuthState step)
    {
        (DbContextOptions<AppDbContext> options, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var containers = new RecordingContainerGateway();
        using PrefillDaemonServiceBase daemon = BuildDaemon(
            PrefillPlatform.Steam, MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true)), containers);
        DaemonSession signingIn = await StartSteamSessionAsync("Player-One", step);
        DaemonSession other = await StartSteamSessionAsync("other-player", DaemonAuthState.Authenticated);
        (PrefillAdminController controller, _) = PrefillCacheChangeTests.NewController(options);
        controller.HttpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        controller.HttpContext.RequestServices = new DaemonLookup { Daemons = { daemon } };

        ActionResult<BannedPrefillUserDto> answer =
            await controller.BanByUsernameAsync(new BanByUsernameRequest { Username = "player-one" });

        Assert.IsType<OkObjectResult>(answer.Result);

        await DaemonTestMethods.InvokePrivateHandlerAsync(
            daemon,
            "ApplyStatusAsync",
            signingIn,
            new DaemonStatus { Status = "logged-in", AccountDisplayName = "Player-One" },
            null);

        Exception? waitFailure = await Record.ExceptionAsync(
            () => WaitUntilAsync(() => !containers.ContainsContainer(signingIn.ContainerId!)));
        Assert.True(
            waitFailure is null && !containers.ContainsContainer(signingIn.ContainerId!),
            $"the Steam prefill of the banned name still runs after finishing sign-in from {step}");
        Assert.True(
            containers.ContainsContainer(other.ContainerId!),
            $"the ban stopped the Steam prefill of another name after finishing sign-in from {step}");

        async Task<DaemonSession> StartSteamSessionAsync(string username, DaemonAuthState authState)
        {
            DaemonSession session = AddGuest(daemon, containers, await SeedGuestAsync(contexts));
            session.Username = username;
            session.AccountUsername = username;
            session.AuthState = authState;
            session.Platform = PrefillPlatform.Steam.ToString();
            await history.CreateSessionAsync(
                session.Id, session.UserId, session.ContainerId, session.ContainerName, session.ExpiresAt, DateTime.UtcNow, PrefillPlatform.Steam.ToString());
            await history.SetUsernameAsync(session.Id, username);
            return session;
        }
    }

    // A finished Steam sign-in asks for bans again. Only the banned name ends: another name, a name whose ban was
    // lifted, and the always-on container of the banned name go on.
    [Fact]
    public async Task AFinishedSteamSignInEndsOnlyTheBannedNameAsync()
    {
        (_, IDbContextFactory<AppDbContext> contexts) = NewDatabase();
        var history = new PrefillSessionService(contexts, NullLogger<PrefillSessionService>.Instance);
        var containers = new RecordingContainerGateway();
        using PrefillDaemonServiceBase daemon = BuildDaemon(
            PrefillPlatform.Steam, MakeDeps(contexts, history, Config(PersistenceMode.FullPersistence, true)), containers);
        DaemonSession banned = await AtThePasswordAsync("Banned-Player");
        DaemonSession other = await AtThePasswordAsync("other-player");
        DaemonSession freed = await AtThePasswordAsync("freed-player");
        DaemonSession alwaysOn = await AtThePasswordAsync("Banned-Player", persistent: true);
        await history.BanUserAsync("banned-player");
        await history.LiftBanAsync((await history.BanUserAsync("freed-player")).Id);

        foreach (DaemonSession session in new[] { other, freed })
        {
            await DaemonTestMethods.InvokePrivateHandlerAsync(
                daemon, "ApplyStatusAsync", session,
                new DaemonStatus { Status = "logged-in", AccountDisplayName = session.Username }, null);
            Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        }
        alwaysOn.AuthState = DaemonAuthState.Authenticated;
        banned.AuthState = DaemonAuthState.Authenticated;
        await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnSessionAuthenticatedAsync");

        await WaitUntilAsync(() => !containers.ContainsContainer(banned.ContainerId!));
        Assert.True(containers.ContainsContainer(other.ContainerId!), "a finished sign-in ended the prefill of another name");
        Assert.True(containers.ContainsContainer(freed.ContainerId!), "a lifted ban ended a prefill");
        Assert.True(containers.ContainsContainer(alwaysOn.ContainerId!), "the ban stopped the always-on container");

        async Task<DaemonSession> AtThePasswordAsync(string username, bool persistent = false)
        {
            DaemonSession session = AddGuest(
                daemon, containers, await SeedGuestAsync(contexts), temporary: !persistent, persistent: persistent);
            session.Username = username;
            session.AccountUsername = username;
            session.AuthState = DaemonAuthState.PasswordRequired;
            session.Platform = PrefillPlatform.Steam.ToString();
            await history.CreateSessionAsync(
                session.Id, session.UserId, session.ContainerId, session.ContainerName, session.ExpiresAt, DateTime.UtcNow, PrefillPlatform.Steam.ToString());
            return session;
        }
    }
}
