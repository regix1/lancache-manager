using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The files that hold a Steam, Epic or Xbox login. A reset of the sessions and a change of the API key end every login,
/// so they leave no copy for any account. A sign-out of the main administrator also takes the damaged file the app kept,
/// which names no owner; the delete of another account leaves that file, because it can be the main administrator's. A
/// save that a crash cut off leaves its half-written file, which goes with the file it was meant to replace.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GameLoginFilesAfterASignOutTests
{
    private static readonly PrefillPlatform[] _platforms = [PrefillPlatform.Steam, PrefillPlatform.Epic, PrefillPlatform.Xbox];

    [Fact]
    public async Task AResetOfTheSessionsLeavesNoGameLoginOnTheDiskAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await SaveLoginsAsync(scene);
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        await using AppDbContext serviceContext = await scene.Database.Factory.CreateDbContextAsync();
        await using ServiceProvider app = DatabaseResetSessionsClearedTests.NewApp(scene.Logins);
        (DatabaseService service, UnifiedOperationTracker tracker, Guid operationId) = DatabaseResetSessionsClearedTests.NewReset(
            scene.Database, serviceContext, app, notifications,
            steam: scene.Processes.SteamOver(scene.Logins),
            xbox: scene.Processes.XboxOver(scene.Logins.Xbox),
            epic: scene.Processes.EpicOver(scene.Logins.Epic));

        await DatabaseResetSessionsClearedTests.RunResetAsync(service, operationId, ["UserSessions"], CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, tracker.GetOperation(operationId)!.Status);
        AssertNoneLeft(scene.Logins, "the reset of the sessions");
    }

    [Fact]
    public async Task AChangedApiKeyLeavesNoGameLoginOnTheDiskAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await SaveLoginsAsync(scene);
        UserSession caller = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        ApiKeyRegenerateResponse response = await ApiKeyRotationTests.RotateAsync(scene.Rotation(caller));

        Assert.Null(response.StageKey);
        AssertNoneLeft(scene.Logins, "the change of the API key");
    }

    [Theory]
    [InlineData("credentials.json.damaged")]
    [InlineData("credentials.json.tmp")]
    public async Task ASignOutOfTheMainAdministratorDeletesTheFileBesideTheLoginAsync(string file)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await SaveLoginsAsync(scene);
        var caller = new IntegrationCaller(owner.Id, Guid.NewGuid(), AuthenticationEnabled: true, OwnsInstallation: true);

        await scene.Processes.SteamOver(scene.Logins).LogoutAsync(caller);
        await scene.Processes.EpicOver(scene.Logins.Epic).LogoutAsync(caller);
        await scene.Processes.XboxOver(scene.Logins.Xbox).LogoutAsync(caller);

        List<string> kept = _platforms.Where(platform => File.Exists(Path.Combine(scene.Logins.Folder(platform), file)))
            .Select(platform => platform.ToString()).ToList();
        Assert.True(kept.Count == 0, $"the sign-out leaves {file} of {string.Join(", ", kept)} on the disk");
        // The saved copies stay for the next sign-in; only a reset and a changed key delete them.
        Assert.All(_platforms, platform => Assert.True(File.Exists(scene.Logins.SavedFile(platform,owner.Id)), $"{platform}"));
    }

    [Fact]
    public async Task AClearedSavedLoginLeavesNoHalfWrittenCopyAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await SaveLoginsAsync(scene);

        scene.Logins.Storage.ClearSavedLogin(owner.Id);
        scene.Logins.Epic.ClearSavedLogin(owner.Id);
        scene.Logins.Xbox.ClearSavedLogin(owner.Id);

        Assert.All(_platforms, platform => Assert.False(File.Exists(scene.Logins.SavedFile(platform,owner.Id)), $"{platform}"));
        List<string> kept = _platforms.Where(platform => File.Exists(scene.Logins.SavedFile(platform,owner.Id) + ".tmp"))
            .Select(platform => platform.ToString()).ToList();
        Assert.True(kept.Count == 0,
            $"the clearing of a saved login leaves its half-written copy of {string.Join(", ", kept)} on the disk");
    }

    [Fact]
    public async Task TheDeleteOfAnotherAccountLeavesTheDamagedFileAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await SaveLoginsAsync(scene);
        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        Guid other = await read.UserAccounts.Where(account => !account.IsMainAdmin).Select(account => account.Id).SingleAsync();

        await AccessService.ClearGameLoginsAsync(scene.App, new HashSet<Guid> { other }, CancellationToken.None);

        Assert.All(_platforms, platform =>
        {
            Assert.False(File.Exists(scene.Logins.SavedFile(platform,other)), $"{platform}: the deleted account's login");
            Assert.True(File.Exists(DamagedFile(scene.Logins, platform)), $"{platform}: the damaged login file");
        });
    }

    // The main administrator is signed in to all three after a damaged login file was replaced, and another account has a
    // saved copy of its own login in each store. The next save of the main administrator's login and of its copy was cut off.
    private static async Task<UserAccount> SaveLoginsAsync(SignInModeScene scene)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount other = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(owner, other);
        IntegrationFixture logins = scene.Logins;
        foreach (PrefillPlatform platform in _platforms)
        {
            File.WriteAllText(Path.Combine(logins.Folder(platform), "credentials.json"), "{\"RefreshToken\":\"cut-off");
        }

        logins.Storage.SaveAuthData(new SteamAuthData { OwnerAccountId = owner.Id, Mode = "authenticated", Username = "steam", RefreshToken = "steam" });
        logins.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = owner.Id, RefreshToken = "epic" });
        logins.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = owner.Id, RefreshToken = "xbox", DeviceKeyPkcs8 = "xbox" });
        logins.Storage.SaveSavedLogin(other.Id, new SteamAuthData { Mode = "authenticated", Username = "steam", RefreshToken = "steam" });
        logins.Epic.SaveSavedLogin(other.Id, new EpicAuthData { RefreshToken = "epic" });
        logins.Xbox.SaveSavedLogin(other.Id, new XboxAuthData { RefreshToken = "xbox", DeviceKeyPkcs8 = "xbox" });
        foreach (PrefillPlatform platform in _platforms)
        {
            foreach (string saved in new[] { Path.Combine(logins.Folder(platform), "credentials.json"), logins.SavedFile(platform,owner.Id) })
            {
                File.Copy(saved, saved + ".tmp");
            }
        }
        Assert.All(_platforms, platform =>
        {
            Assert.True(File.Exists(DamagedFile(logins, platform)), $"{platform}: no damaged login file was kept");
            Assert.True(File.Exists(logins.SavedFile(platform,owner.Id)), $"{platform}: no saved copy for the owner");
            Assert.True(File.Exists(logins.SavedFile(platform,other.Id)), $"{platform}: no saved copy for the other account");
        });
        return owner;
    }

    private static void AssertNoneLeft(IntegrationFixture logins, string ending)
    {
        List<string> left = _platforms.SelectMany(platform => Directory
                .EnumerateFiles(logins.Folder(platform), "*", SearchOption.AllDirectories)
                .Select(file => $"{platform}/{Path.GetRelativePath(logins.Folder(platform), file).Replace('\\', '/')}"))
            .Order().ToList();
        Assert.True(left.Count == 0, $"{ending} leaves {left.Count} files with a game login on the disk: {string.Join(", ", left)}");
    }

    private static string DamagedFile(IntegrationFixture logins, PrefillPlatform platform)
        => Path.Combine(logins.Folder(platform), "credentials.json.damaged");
}
