using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A stored Steam, Epic or Xbox login whose account the database does not hold goes at the start of the app, and one the
/// disk does not let go is forgotten. The logins of present accounts and one without an owner stay. A sign-in asks for
/// its account first, and a question without an answer changes nothing.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LoginOfAMissingAccountTests
{
    [Fact]
    public async Task TheStartRemovesOnlyTheLoginsOfMissingAccountsAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        IntegrationFixture logins = scene.Logins;
        Guid present = await SeedOwnerAsync(scene);
        Guid missing = Guid.NewGuid();
        logins.Storage.SaveAuthData(Steam(missing));
        logins.Storage.SaveSavedLogin(present, Steam(present));
        logins.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = present, RefreshToken = "epic" });
        logins.Epic.SaveSavedLogin(missing, new EpicAuthData { RefreshToken = "epic" });
        logins.Xbox.SaveAuthData(new XboxAuthData { RefreshToken = "xbox", DeviceKeyPkcs8 = "xbox" });

        await scene.StartAsync();

        Assert.Null(logins.FreshStorage().GetAuthData().RefreshToken);
        Assert.Equal("key", logins.FreshStorage().GetAuthData().SteamApiKey);
        Assert.False(File.Exists(logins.SavedFile(PrefillPlatform.Steam, missing)), "the missing account's copy of the Steam login");
        Assert.True(File.Exists(logins.SavedFile(PrefillPlatform.Steam, present)), "the present account's copy of the Steam login");
        Assert.Equal("epic", logins.Epic.GetAuthData().RefreshToken);
        Assert.True(File.Exists(logins.SavedFile(PrefillPlatform.Epic, present)), "the present account's copy of the Epic login");
        Assert.False(File.Exists(logins.SavedFile(PrefillPlatform.Epic, missing)), "the missing account's copy of the Epic login");
        Assert.Equal("xbox", logins.Xbox.GetAuthData().RefreshToken);
    }

    /// <summary>Steam's files cannot be deleted. Its login is forgotten once, its Web API key stays, and Epic's login goes.</summary>
    [Fact]
    public async Task ALoginTheDiskKeepsIsForgottenAndTheWebApiKeyStaysAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        IntegrationFixture logins = scene.Logins;
        Guid present = await SeedOwnerAsync(scene);
        Guid missing = Guid.NewGuid();
        logins.Storage.SaveAuthData(Steam(missing));
        logins.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = missing, RefreshToken = "epic" });
        int removed = 0, removalEnded = 0;
        logins.Storage.ActiveLoginRemoved += () => removed++;
        logins.Storage.ActiveLoginRemovalEnded += () => removalEnded++;
        long version = logins.Storage.IntegrationVersion;
        logins.Storage.FailDelete = true;

        await scene.StartAsync();

        Assert.Equal((null, "key"), (logins.Storage.GetAuthData().RefreshToken, logins.Storage.GetAuthData().SteamApiKey));
        Assert.Equal((1, 1), (removed, removalEnded));
        Assert.False(logins.Storage.IsIntegrationCurrent(version), "whoever holds the login does not notice that it ended");
        Assert.NotNull(logins.Storage.GetCurrentIntegrationSnapshot());
        Assert.True(logins.Storage.GetIntegrationAccess(new IntegrationCaller(present, Guid.NewGuid(), true)).CanSignIn);
        Assert.Null(logins.Epic.GetAuthData().RefreshToken);

        logins.Storage.FailDelete = false;
        logins.Storage.SetSteamApiKey("new-key", present);
        SteamAuthData stored = logins.FreshStorage().GetAuthData();
        Assert.Equal((null, "new-key"), (stored.RefreshToken, stored.SteamApiKey));
    }

    [Fact]
    public async Task ACopiesFolderThatCannotBeListedDoesNotKeepTheLoginInUseAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await SeedOwnerAsync(scene);
        scene.Logins.Storage.SaveAuthData(Steam(Guid.NewGuid()));
        string copies = Path.Combine(scene.Logins.Folder(PrefillPlatform.Steam), "saved");
        Directory.Delete(copies, recursive: true);
        // A link to itself refuses every access, on each user account.
        Directory.CreateSymbolicLink(copies, copies);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => Directory.GetFiles(copies)));

        await scene.StartAsync();

        Assert.Null(scene.Logins.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AnActiveLoginThatCannotBeReadDoesNotKeepTheCopiesAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        await SeedOwnerAsync(scene);
        Guid missing = Guid.NewGuid();
        scene.Logins.Storage.SaveSavedLogin(missing, Steam(missing));
        scene.Logins.Storage.FailRead = true;

        await scene.StartAsync();

        Assert.False(File.Exists(scene.Logins.SavedFile(PrefillPlatform.Steam, missing)), "the missing account's copy is still there");
    }

    /// <summary>Before the account goes, a clear the disk refuses leaves its login in use, because the account stays too.</summary>
    [Fact]
    public async Task AClearThatFailsBeforeTheDeleteKeepsTheLoginAsync()
    {
        using var fixture = new IntegrationFixture();
        fixture.Seed();
        fixture.Storage.FailDelete = true;

        await Assert.ThrowsAsync<IOException>(() => fixture.Storage.ClearAccountLoginsAsync(
            new HashSet<Guid> { fixture.Owner.AccountId!.Value }, CancellationToken.None));

        Assert.Equal("token", fixture.Storage.GetAuthData().RefreshToken);
    }

    /// <summary>
    /// The database does not say whether the account exists, or the person leaves while it is asked. Nothing is stored or
    /// left open, the login in use stays, and the same sign-in is let in once the database answers.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnansweredQuestionForTheAccountChangesNothingAsync(bool personLeaves)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        UserAccount account = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await EventWindowLinkTests.SeedAsync(database, account);
        var blocking = new BlockingDbContexts(database.Factory);
        var away = new SwitchableDbContextFactory();
        string root = Path.Combine(Path.GetTempPath(), $"lm-missing-account-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            (IPathResolver paths, SecureStateEncryptionService encryption, _) = OperationRepairTests.StateParts(root);
            await using ServiceProvider services = new ServiceCollection().AddLogging()
                .AddSingleton(paths).AddSingleton(encryption)
                .AddSingleton<IDbContextFactory<AppDbContext>>(personLeaves ? blocking : away)
                .BuildServiceProvider();
            SteamAuthStorageService store = ActivatorUtilities.CreateInstance<SteamAuthStorageService>(services);
            store.SaveAuthData(Steam(account.Id));
            var caller = new IntegrationCaller(account.Id, Guid.NewGuid(), true, true);
            Guid attempt = Guid.NewGuid();
            long version = store.IntegrationVersion;

            using var leaving = new CancellationTokenSource();
            Task<IntegrationLogin> signIn = store.BeginIntegrationLoginAsync(caller, attempt, cancellationToken: leaving.Token);
            if (personLeaves)
            {
                await Task.WhenAny(signIn, blocking.FirstCreateStarted.Task).WaitAsync(TimeSpan.FromSeconds(30));
                await leaving.CancelAsync();
            }
            Exception? refusal = await Record.ExceptionAsync(() => signIn.WaitAsync(TimeSpan.FromSeconds(30)));

            Assert.True(personLeaves ? refusal is OperationCanceledException : refusal is InvalidOperationException,
                $"the sign-in was let in without its account: {refusal}");
            Assert.True(store.IsIntegrationCurrent(version), "the refused sign-in changed the store");
            Assert.Equal("steam", store.GetAuthData().RefreshToken);
            away.Recover(database.Factory);
            IntegrationLogin login = await store.BeginIntegrationLoginAsync(caller, attempt).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(attempt, login.AttemptId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static SteamAuthData Steam(Guid owner) => new()
    {
        OwnerAccountId = owner,
        Mode = "authenticated",
        Username = "steam-account",
        RefreshToken = "steam",
        SteamApiKey = "key"
    };

    private static async Task<Guid> SeedOwnerAsync(SignInModeScene scene)
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await scene.SeedAsync(owner);
        return owner.Id;
    }
}
