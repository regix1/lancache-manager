using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// An account's saved copy can stay behind when a newer login replaced it: the folder refused both the write of the new
/// login and the delete of the older one, a renewal could not be saved, or the service refused the newer login. The older
/// login is never handed out again: not after a sign-out, and not after a restart, whenever the folder opens again.
/// </summary>
public sealed class SavedLoginReplacedInARefusedFolderTests : IDisposable
{
    private const string OlderToken = "older-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-saved-login-replaced-" + Guid.NewGuid().ToString("N"));
    private readonly IntegrationCaller _owner = new(Guid.NewGuid(), Guid.NewGuid(), true);

    private enum FolderOpens
    {
        BeforeTheSignOut,
        AfterTheSignOut,
        AfterTheRestart
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ALoginReplacedWhileItsFolderRefusedNeverComesBackAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        List<string> cameBack =
        [
            .. await SignInAgainAndOutAsync(
                "Steam",
                (paths, encryption) => new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, paths, encryption),
                (account, token) => new SteamAuthData { OwnerAccountId = account, Mode = "authenticated", RefreshToken = token },
                auth => auth.RefreshToken),
            .. await SignInAgainAndOutAsync(
                "Epic",
                (paths, encryption) => new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption),
                (account, token) => new EpicAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken),
            .. await SignInAgainAndOutAsync(
                "Xbox",
                (paths, encryption) => new XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption),
                (account, token) => new XboxAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken)
        ];

        Assert.True(cameBack.Count == 0,
            "the older login came back after a newer sign-in replaced it and signed out: " + string.Join("; ", cameBack));
    }

    /// <summary>
    /// A renewal spends the saved login for a new one, and the new one cannot be written. The new one stays in force, and
    /// the spent one is not handed out after the sign-out.
    /// </summary>
    [Fact]
    public async Task ALoginSpentForARenewalThatCouldNotBeSavedNeverComesBackAsync()
    {
        var cameBack = new List<string>();
        foreach (bool accountCopyRefused in new[] { false, true })
        {
            using var fixture = new IntegrationFixture();
            fixture.Storage.SaveAuthData(fixture.Credentials(OlderToken));
            Guid account = fixture.Owner.AccountId!.Value;
            fixture.Storage.FailActiveWrite = true;
            fixture.Storage.FailSavedWrite = accountCopyRefused;
            await using (IntegrationLease lease = await fixture.Storage.AcquireIntegrationLoginAsync(fixture.Owner))
            {
                Assert.Throws<IOException>(() => fixture.Storage.TryUpdateAuth(
                    fixture.Storage.IntegrationVersion, auth => auth.RefreshToken = "renewed-token", committed: null, lease));
            }
            Assert.Equal("renewed-token", fixture.Storage.GetAuthData().RefreshToken);
            fixture.Storage.FailActiveWrite = false;
            fixture.Storage.FailSavedWrite = false;

            await using (IntegrationLease release = await fixture.Storage.BeginIntegrationReleaseAsync(fixture.Owner))
            {
                fixture.Storage.CompleteIntegrationRelease(release);
            }

            if (fixture.Storage.GetSavedLogin(account).RefreshToken == OlderToken)
            {
                cameBack.Add($"in the running app (the account's copy could not be written: {accountCopyRefused})");
            }
            if (fixture.FreshStorage().GetSavedLogin(account).RefreshToken == OlderToken)
            {
                cameBack.Add($"in the restarted app (the account's copy could not be written: {accountCopyRefused})");
            }
        }

        Assert.True(cameBack.Count == 0,
            "the login a renewal had spent came back after the sign-out: " + string.Join("; ", cameBack));
    }

    /// <summary>The service refuses the login in force, and the account's copy still holds the one before it.</summary>
    [Fact]
    public void ALoginOlderThanTheRefusedOneNeverComesBack()
    {
        using var fixture = new IntegrationFixture();
        fixture.Storage.SaveAuthData(fixture.Credentials(OlderToken));
        fixture.Storage.SaveAuthData(fixture.Credentials("newer-token"), saveSavedLogin: false);
        Guid account = fixture.Owner.AccountId!.Value;

        fixture.Storage.InvalidateAuthData();

        Assert.Null(fixture.Storage.GetAuthData().RefreshToken);
        Assert.True(fixture.Storage.GetSavedLogin(account).RefreshToken != OlderToken
                && fixture.FreshStorage().GetSavedLogin(account).RefreshToken != OlderToken,
            "the login in force was refused, and the account's older login came back in its place");
    }

    /// <summary>Steam refuses the login of the running session, and the account's copy still holds the one before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoginOlderThanTheOneSteamRefusedNeverComesBack(bool refusedAtTheLogon)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        fixture.Storage.SaveSavedLogin(
            fixture.Owner, new SteamAuthData { Mode = "authenticated", Username = "user", RefreshToken = OlderToken });

        if (refusedAtTheLogon)
        {
            fixture.LoggedOn(EResult.InvalidPassword);
        }
        else
        {
            fixture.LoggedOff(EResult.InvalidPassword);
        }

        Assert.False(fixture.Service.IsSteamAuthenticated);
        Assert.True(fixture.Storage.GetSavedLogin(fixture.Owner).RefreshToken != OlderToken,
            "Steam refused the login in force, and the account's older login came back in its place");
        Assert.Equal("other-token", fixture.Storage.GetSavedLogin(fixture.OtherOwner).RefreshToken);
    }

    /// <summary>
    /// An account signed in, and the app's own sign-in was turned off since. The service refuses that login during the app's
    /// work, so neither it nor an older one comes back for the account.
    /// </summary>
    [Fact]
    public async Task ALoginRefusedWhileTheAppHasNoSignInNeverComesBackAsync()
    {
        List<string> cameBack =
        [
            .. await RefuseWithoutAppSignInAsync(
                "Epic",
                (paths, encryption) => new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption),
                (account, token) => new EpicAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken),
            .. await RefuseWithoutAppSignInAsync(
                "Xbox",
                (paths, encryption) => new XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption),
                (account, token) => new XboxAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken)
        ];

        Assert.True(cameBack.Count == 0,
            "the service refused the login in force, and the account still gets a login back: " + string.Join("; ", cameBack));
    }

    /// <summary>
    /// The service refuses the login while the app can neither remove the account's copy nor write anything beside it. The
    /// folder opens, and the next refusal finishes what the first one could not do.
    /// </summary>
    [Fact]
    public void ALoginRefusedAgainOnceTheFolderOpensNeverComesBack()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var cameBack = new List<string>();
        foreach (bool wholeFolderRefused in new[] { false, true })
        {
            foreach (bool copyIsOlder in new[] { false, true })
            {
                using var fixture = new IntegrationFixture();
                fixture.Storage.SaveAuthData(fixture.Credentials(OlderToken));
                fixture.Storage.SaveAuthData(fixture.Credentials("newer-token"), saveSavedLogin: !copyIsOlder);
                Guid account = fixture.Owner.AccountId!.Value;
                string folder = wholeFolderRefused
                    ? fixture.Storage.GetAuthDirectory()
                    : Path.Combine(fixture.Storage.GetAuthDirectory(), "saved");

                RefusedFolder.Refuse(folder, fixture.SavedPath(account));
                _ = Record.Exception(fixture.Storage.InvalidateAuthData);
                RefusedFolder.Open(folder);
                fixture.Storage.InvalidateAuthData();

                string copy = $"{(copyIsOlder ? "the older login" : "the refused login")}, refused folder: "
                    + (wholeFolderRefused ? "the whole login folder" : "the accounts' copies");
                if (fixture.Storage.GetSavedLogin(account).RefreshToken is not null)
                {
                    cameBack.Add($"{copy}, in the running app");
                }
                if (fixture.FreshStorage().GetSavedLogin(account).RefreshToken is not null)
                {
                    cameBack.Add($"{copy}, in the restarted app");
                }
            }
        }

        Assert.True(cameBack.Count == 0,
            "the login was refused twice, and the account still gets a login back: " + string.Join("; ", cameBack));
    }

    /// <summary>The cases of one store in which a login came back after its refusal while the app had no sign-in of its own.</summary>
    private async Task<List<string>> RefuseWithoutAppSignInAsync<TAuth, TPersisted>(
        string service,
        Func<IPathResolver, SecureStateEncryptionService, AuthFileStorageServiceBase<TAuth, TPersisted>> create,
        Func<Guid, string, TAuth> login,
        Func<TAuth, string?> token)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        var cameBack = new List<string>();
        Guid account = _owner.AccountId!.Value;
        foreach (bool copyIsOlder in new[] { false, true })
        {
            (IPathResolver paths, SecureStateEncryptionService encryption, _) =
                OperationRepairTests.StateParts(Path.Combine(_root, $"{service}-{copyIsOlder}"));
            AuthFileStorageServiceBase<TAuth, TPersisted> running = create(paths, encryption);
            running.SaveAuthData(login(account, OlderToken));
            running.SaveAuthData(login(account, "newer-token"), saveSavedLogin: !copyIsOlder);

            await using (IntegrationLease lease = await running.AcquireIntegrationLoginAsync(new IntegrationCaller(null, null, false)))
            {
                Assert.True(running.TryInvalidateAuth(running.IntegrationVersion, invalidated: null, lease));
            }

            Assert.Null(token(running.GetAuthData()));
            string copy = $"{service}, {(copyIsOlder ? "the older login" : "the refused login")}";
            if (token(running.GetSavedLogin(account)) is not null)
            {
                cameBack.Add($"{copy}, in the running app");
            }
            if (token(create(paths, encryption).GetSavedLogin(account)) is not null)
            {
                cameBack.Add($"{copy}, in the restarted app");
            }
        }
        return cameBack;
    }

    /// <summary>The cases of one store in which the older login came back.</summary>
    private async Task<List<string>> SignInAgainAndOutAsync<TAuth, TPersisted>(
        string service,
        Func<IPathResolver, SecureStateEncryptionService, AuthFileStorageServiceBase<TAuth, TPersisted>> create,
        Func<Guid, string, TAuth> login,
        Func<TAuth, string?> token)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        var cameBack = new List<string>();
        Guid account = _owner.AccountId!.Value;
        foreach (FolderOpens opens in Enum.GetValues<FolderOpens>())
        {
            (IPathResolver paths, SecureStateEncryptionService encryption, _) =
                OperationRepairTests.StateParts(Path.Combine(_root, $"{service}-{opens}"));
            AuthFileStorageServiceBase<TAuth, TPersisted> running = create(paths, encryption);
            running.SaveAuthData(login(account, OlderToken));
            Assert.Equal(OlderToken, token(create(paths, encryption).GetSavedLogin(account)));

            IntegrationLogin attempt = await running.BeginIntegrationLoginAsync(_owner);
            string folder = Path.Combine(running.GetAuthDirectory(), "saved");
            RefusedFolder.Refuse(folder, Path.Combine(folder, $"{account:N}.json"));
            Assert.True(running.CompleteIntegrationLogin(attempt, login(account, "newer-token")));

            if (opens == FolderOpens.BeforeTheSignOut)
            {
                RefusedFolder.Open(folder);
            }
            await using (IntegrationLease release = await running.BeginIntegrationReleaseAsync(_owner))
            {
                running.CompleteIntegrationRelease(release);
            }
            if (opens == FolderOpens.AfterTheSignOut)
            {
                RefusedFolder.Open(folder);
            }
            if (token(running.GetSavedLogin(account)) == OlderToken)
            {
                cameBack.Add($"{service}, folder open again {opens}, in the running app");
            }

            AuthFileStorageServiceBase<TAuth, TPersisted> restarted = create(paths, encryption);
            if (opens == FolderOpens.AfterTheRestart)
            {
                _ = restarted.GetSavedLogin(account);
                RefusedFolder.Open(folder);
            }
            if (token(restarted.GetSavedLogin(account)) == OlderToken)
            {
                cameBack.Add($"{service}, folder open again {opens}, in the restarted app");
            }
        }
        return cameBack;
    }
}
