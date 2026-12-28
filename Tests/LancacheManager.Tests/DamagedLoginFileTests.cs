using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A saved Steam, Epic or Xbox login file whose text is damaged, and the unfinished file a full disk leaves beside it,
/// never lock a service or an account for good. The main administrator signs in over the damaged file, and until that
/// sign-in is saved no other account can take the service. A file the app may not open keeps its refusal.
/// </summary>
// The shared session is process-wide (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DamagedLoginFileTests
{
    private const string DamagedText = "{\"OwnerAccountId\":\"0f";

    [Fact]
    public async Task ADamagedLoginFileLeavesAWayBackInAndStopsNoAccountDeleteAsync()
    {
        var wrong = new List<string>();
        foreach (LoginStore store in EveryLoginStore())
        {
            await store.CheckSignInAsync(wrong);
            await store.CheckSignInOffAsync(wrong);
            await store.CheckAccountDeleteAsync(wrong);
        }

        await CheckSteamStatusAsync(wrong);
        await CheckSteamWebApiKeyAsync(wrong);

        Assert.True(wrong.Count == 0, "with a damaged saved login file these do not hold:" + Environment.NewLine
            + string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public async Task AFullDiskDuringALoginSaveStopsNoLaterAccountDeleteAsync()
    {
        // /dev/full refuses each write with "no space left on device", which only Linux has.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var wrong = new List<string>();
        foreach (LoginStore store in EveryLoginStore())
        {
            await store.CheckFullDiskAsync(wrong);
        }

        Assert.True(wrong.Count == 0, "after a login save on a full disk these do not hold:" + Environment.NewLine
            + string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public async Task ALeftoverRenewalFileGoesWithItsLoginAndStaysForAnotherAccountAsync()
    {
        var wrong = new List<string>();
        foreach (LoginStore store in EveryLoginStore())
        {
            await store.CheckLeftoverRenewalFileAsync(wrong);
        }

        Assert.True(wrong.Count == 0, "beside a leftover renewal file these do not hold:" + Environment.NewLine
            + string.Join(Environment.NewLine, wrong));
    }

    private static List<LoginStore> EveryLoginStore()
    {
        List<LoginStore> stores = typeof(AuthFileStorageServiceBase<,>).Assembly.GetTypes()
            .Where(UnreadableSavedLoginTests.IsLoginStore)
            .Select(StoreOf)
            .ToList();
        Assert.NotEmpty(stores);
        return stores;
    }

    private static LoginStore StoreOf(Type type) => type.Name switch
    {
        nameof(SteamAuthStorageService) => new LoginStore<SteamAuthData, PersistedSteamAuthData>(
            "Steam",
            (paths, encryption) => new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, paths, encryption),
            logins => logins.Storage,
            (owner, token) => new SteamAuthData { OwnerAccountId = owner, Mode = "authenticated", RefreshToken = token },
            auth => auth.RefreshToken),
        nameof(EpicAuthStorageService) => new LoginStore<EpicAuthData, PersistedEpicAuthData>(
            "Epic",
            (paths, encryption) => new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption),
            logins => logins.Epic,
            (owner, token) => new EpicAuthData { OwnerAccountId = owner, RefreshToken = token },
            auth => auth.RefreshToken),
        nameof(XboxAuthStorageService) => new LoginStore<XboxAuthData, PersistedXboxAuthData>(
            "Xbox",
            (paths, encryption) => new XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption),
            logins => logins.Xbox,
            (owner, token) => new XboxAuthData { OwnerAccountId = owner, RefreshToken = token },
            auth => auth.RefreshToken),
        _ => throw new InvalidOperationException($"{type.Name} keeps a login file and has no case here.")
    };

    // The status request of the Steam card reads the login a second time, through the state service.
    private static async Task CheckSteamStatusAsync(List<string> wrong)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        (UserSession owner, _) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(installation);
        using var steam = new SteamKit2ServiceMappingCancelTests.ServiceHarness(NullLogger<SteamKit2Service>.Instance);
        await File.WriteAllTextAsync(
            StateTestMethods.SteamStoreOf(steam.State).GetCredentialsFilePath(), DamagedText);

        await HoldsAsync(wrong, "Steam: the status answers \"not signed in\" and offers the main administrator the recovery", async () =>
        {
            ActionResult<SteamAuthStatusResponse> answer = await installation
                .Controller<SteamAuthController>(owner, steam.Service, steam.State).GetStatus();
            return Assert.IsType<OkObjectResult>(answer.Result).Value is SteamAuthStatusResponse
            {
                IsAuthenticated: false, CanRecover: true
            };
        });
    }

    private static async Task CheckSteamWebApiKeyAsync(List<string> wrong)
    {
        await InNewFolderAsync((paths, encryption) =>
        {
            SteamAuthStorageService NewStore() => new(NullLogger<SteamAuthStorageService>.Instance, paths, encryption);
            SteamWebApiService NewService() => new(NullLogger<SteamWebApiService>.Instance,
                DispatchProxy.Create<IHttpClientFactory, NullReturningProxy>(), NewStore());

            File.WriteAllText(NewStore().GetCredentialsFilePath(), DamagedText);
            Holds(wrong, "Steam: the Web API key can be removed", () =>
            {
                NewService().RemoveApiKey();
                return true;
            });

            File.WriteAllText(NewStore().GetCredentialsFilePath(), DamagedText);
            Holds(wrong, "Steam: a new Web API key is saved and is there after a restart", () =>
            {
                NewService().SaveApiKey("web-api-key");
                return NewStore().GetAuthData().SteamApiKey == "web-api-key";
            });
            return Task.CompletedTask;
        });
    }

    private static async Task InNewFolderAsync(Func<IPathResolver, SecureStateEncryptionService, Task> check)
    {
        string root = CanceledClearCacheScanTests.NewRoot("damaged-login");
        try
        {
            (IPathResolver paths, SecureStateEncryptionService encryption, _) = OperationRepairTests.StateParts(root);
            await check(paths, encryption);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Holds(List<string> wrong, string expected, Func<bool> check)
    {
        bool held = false;
        Exception? failure = Record.Exception(() => { held = check(); });
        if (!held) wrong.Add($"{expected} ({failure?.Message ?? "answered otherwise"})");
    }

    private static async Task HoldsAsync(List<string> wrong, string expected, Func<Task<bool>> check)
    {
        bool held = false;
        Exception? failure = await Record.ExceptionAsync(async () => held = await check());
        if (!held) wrong.Add($"{expected} ({failure?.Message ?? "answered otherwise"})");
    }

    private abstract class LoginStore
    {
        public abstract Task CheckSignInAsync(List<string> wrong);
        public abstract Task CheckSignInOffAsync(List<string> wrong);
        public abstract Task CheckAccountDeleteAsync(List<string> wrong);
        public abstract Task CheckFullDiskAsync(List<string> wrong);
        public abstract Task CheckLeftoverRenewalFileAsync(List<string> wrong);
    }

    private sealed class LoginStore<TAuth, TPersisted>(
        string name,
        Func<IPathResolver, SecureStateEncryptionService, AuthFileStorageServiceBase<TAuth, TPersisted>> create,
        Func<IntegrationFixture, AuthFileStorageServiceBase<TAuth, TPersisted>> installed,
        Func<Guid?, string, TAuth> login,
        Func<TAuth, string?> token) : LoginStore
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        private static readonly IntegrationCaller SignInOff = new(null, null, false);
        private readonly IntegrationCaller _mainAdmin = new(Guid.NewGuid(), Guid.NewGuid(), true, true);
        private readonly IntegrationCaller _member = new(Guid.NewGuid(), Guid.NewGuid(), true);

        public override Task CheckSignInAsync(List<string> wrong) => InNewFolderAsync(async (paths, encryption) =>
        {
            AuthFileStorageServiceBase<TAuth, TPersisted> NewStore() => create(paths, encryption);
            string file = NewStore().GetCredentialsFilePath();
            await File.WriteAllTextAsync(file, DamagedText);

            Holds(wrong, $"{name}: the status offers the main administrator the recovery",
                () => NewStore().GetIntegrationAccess(_mainAdmin).CanRecover);
            await MemberIsRefusedAsync(wrong, NewStore(), "before any sign-in");

            // Each way a try ends without a saved login, seen by the same process and after a restart.
            foreach (string ending in new[] { "canceled", "failed", "cut by a restart" })
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = NewStore();
                await HoldsAsync(wrong, $"{name}: the main administrator can start a sign-in that is then {ending}", async () =>
                {
                    IntegrationLogin attempt = await store.BeginIntegrationLoginAsync(_mainAdmin, recover: true);
                    if (ending == "canceled") store.CancelIntegrationLogin(_mainAdmin, attempt.AttemptId);
                    if (ending == "failed") store.FinishIntegrationLogin(attempt);
                    return true;
                });
                if (ending != "cut by a restart")
                    await MemberIsRefusedAsync(wrong, store, $"after a sign-in that was {ending}");
                await MemberIsRefusedAsync(wrong, NewStore(), $"after a sign-in that was {ending} and a restart");
            }

            await HoldsAsync(wrong, $"{name}: the main administrator's new login is saved and is there after a restart", async () =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = NewStore();
                IntegrationLogin attempt = await store.BeginIntegrationLoginAsync(_mainAdmin, recover: true);
                return store.CompleteIntegrationLogin(attempt, login(_mainAdmin.AccountId, "new-token"))
                    && token(NewStore().GetAuthData()) == "new-token";
            });
            Holds(wrong, $"{name}: the new login belongs to the main administrator",
                () => NewStore().GetIntegrationAccess(_member).OwnershipReason == "owned-by-another-account");
            Holds(wrong, $"{name}: the damaged file is set aside beside the new one",
                () => File.ReadAllText(file) != DamagedText
                    && Directory.GetFiles(Path.GetDirectoryName(file)!).Any(kept => File.ReadAllText(kept) == DamagedText));

            // A folder in place of the login file refuses each read of it with an access error.
            File.Delete(file);
            Directory.CreateDirectory(file);
            Exception? refusal = Record.Exception(() => NewStore().GetIntegrationAccess(_mainAdmin));
            if (refusal is not ServiceUnavailableException { StageKey: "errors.integration.loginFileUnreadable" })
                wrong.Add($"{name}: a login file the app may not open keeps its refusal ({refusal?.Message ?? "answered"})");
        });

        public override async Task CheckSignInOffAsync(List<string> wrong)
        {
            await InNewFolderAsync(async (paths, encryption) =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> NewStore() => create(paths, encryption);
                await File.WriteAllTextAsync(NewStore().GetCredentialsFilePath(), DamagedText);
                await HoldsAsync(wrong, $"{name}: with sign-in off a new login is saved and is there after a restart", async () =>
                {
                    AuthFileStorageServiceBase<TAuth, TPersisted> store = NewStore();
                    IntegrationLogin attempt = await store.BeginIntegrationLoginAsync(SignInOff);
                    return store.CompleteIntegrationLogin(attempt, login(null, "shared-token"))
                        && token(NewStore().GetAuthData()) == "shared-token";
                });
            });

            // No caller is the app itself, which signs the services out when the API key changes.
            foreach (IntegrationCaller? caller in new[] { SignInOff, null })
            {
                await InNewFolderAsync(async (paths, encryption) =>
                {
                    AuthFileStorageServiceBase<TAuth, TPersisted> NewStore() => create(paths, encryption);
                    await File.WriteAllTextAsync(NewStore().GetCredentialsFilePath(), DamagedText);
                    await HoldsAsync(wrong,
                        $"{name}: the sign-out of {(caller is null ? "an API key change" : "a page with sign-in off")} ends signed out", async () =>
                    {
                        AuthFileStorageServiceBase<TAuth, TPersisted> store = NewStore();
                        await using (IntegrationLease release = await store.BeginIntegrationReleaseAsync(caller))
                            store.CompleteIntegrationRelease(release);
                        return token(NewStore().GetAuthData()) is null && NewStore().GetIntegrationAccess(SignInOff).CanSignIn;
                    });
                });
            }
        }

        private async Task MemberIsRefusedAsync(
            List<string> wrong, AuthFileStorageServiceBase<TAuth, TPersisted> store, string moment)
        {
            Holds(wrong, $"{name}: the status refuses another account {moment}",
                () => store.GetIntegrationAccess(_member) is { CanSignIn: false, CanRecover: false });
            Exception? refusal = await Record.ExceptionAsync(() => store.BeginIntegrationLoginAsync(_member, recover: true));
            if (refusal is null) wrong.Add($"{name}: a sign-in of another account is refused {moment}");
        }

        public override async Task CheckAccountDeleteAsync(List<string> wrong)
        {
            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                string file = installed(installation.Logins).GetCredentialsFilePath();
                await File.WriteAllTextAsync(file, DamagedText);
                await HoldsAsync(wrong, $"{name}: an account is deleted while the login file is damaged", delete);
                Holds(wrong, $"{name}: that delete leaves the damaged file where it is",
                    () => File.ReadAllText(file) == DamagedText);
            });

            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                string file = installed(installation.Logins).GetCredentialsFilePath();
                await File.WriteAllTextAsync(file,
                    $$"""{"OwnerAccountId":"{{memberId}}","RefreshToken":"ENC2:member-token","AddedLater":true}""");
                await HoldsAsync(wrong, $"{name}: an account is deleted whose login a newer version saved", delete);
                Holds(wrong, $"{name}: that delete takes the account's login with it",
                    () => !File.Exists(file) || !File.ReadAllText(file).Contains("member-token", StringComparison.Ordinal));
            });

            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                string file = installed(installation.Logins).GetCredentialsFilePath();
                File.Delete(file);
                Directory.CreateDirectory(file);
                if (await Record.ExceptionAsync(delete) is null)
                    wrong.Add($"{name}: an account delete stops while the app may not open the login file");
            });
        }

        public override async Task CheckFullDiskAsync(List<string> wrong)
        {
            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = installed(installation.Logins);
                Guid ownerId = installation.Logins.Owner.AccountId!.Value;
                string unfinished = store.GetCredentialsFilePath() + ".tmp";
                store.SaveAuthData(login(ownerId, "kept-token"));
                File.CreateSymbolicLink(unfinished, "/dev/full");
                Exception? full = Record.Exception(() => store.SaveAuthData(login(ownerId, "next-token")));
                Assert.True(full is IOException, $"the save did not fail as on a full disk ({full?.Message}), so this proves nothing");
                if (new FileInfo(unfinished).LinkTarget is not null)
                {
                    wrong.Add($"{name}: a save that fails takes its unfinished file with it");
                    // A read of the device never ends, so the empty file a full disk leaves takes its place.
                    File.Delete(unfinished);
                    await File.WriteAllTextAsync(unfinished, string.Empty);
                }

                await HoldsAsync(wrong, $"{name}: an account is deleted after a save on a full disk", delete);
                Holds(wrong, $"{name}: the login saved before the full disk is kept",
                    () => token(store.GetAuthData()) == "kept-token");
            });

            // An unfinished file from an earlier version is there before the first save of this one.
            foreach (string left in new[] { string.Empty, DamagedText })
            {
                await DeleteMemberAsync(async (installation, memberId, delete) =>
                {
                    AuthFileStorageServiceBase<TAuth, TPersisted> store = installed(installation.Logins);
                    store.SaveAuthData(login(installation.Logins.Owner.AccountId, "kept-token"));
                    await File.WriteAllTextAsync(store.GetCredentialsFilePath() + ".tmp", left);
                    await HoldsAsync(wrong, $"{name}: an account is deleted beside an unfinished file holding '{left}'", delete);
                    Holds(wrong, $"{name}: the saved login beside the unfinished file '{left}' is kept",
                        () => token(store.GetAuthData()) == "kept-token");
                });
            }
        }

        public override async Task CheckLeftoverRenewalFileAsync(List<string> wrong)
        {
            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = installed(installation.Logins);
                string renewalPath = store.GetCredentialsFilePath() + ".renewal";
                store.SaveAuthData(login(memberId, "member-token"));
                await File.WriteAllTextAsync(renewalPath, "leftover-renewal");
                await HoldsAsync(wrong, $"{name}: deleting the main login owner succeeds", delete);
                Holds(wrong, $"{name}: deleting the main login owner removes the leftover renewal file",
                    () => !File.Exists(renewalPath));
            });

            await DeleteMemberAsync(async (installation, memberId, delete) =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = installed(installation.Logins);
                string renewalPath = store.GetCredentialsFilePath() + ".renewal";
                store.SaveAuthData(login(installation.Logins.Owner.AccountId, "owner-token"));
                await File.WriteAllTextAsync(renewalPath, "leftover-renewal");
                await HoldsAsync(wrong, $"{name}: deleting another account succeeds", delete);
                Holds(wrong, $"{name}: deleting another account keeps the leftover renewal file",
                    () => File.Exists(renewalPath));
            });

            await InNewFolderAsync(async (paths, encryption) =>
            {
                AuthFileStorageServiceBase<TAuth, TPersisted> store = create(paths, encryption);
                string renewalPath = store.GetCredentialsFilePath() + ".renewal";
                store.SaveAuthData(login(null, "shared-token"));
                await File.WriteAllTextAsync(renewalPath, "leftover-renewal");
                await using (IntegrationLease release = await store.BeginIntegrationReleaseAsync(SignInOff))
                    store.CompleteIntegrationRelease(release);
                Holds(wrong, $"{name}: logging out removes the leftover renewal file",
                    () => !File.Exists(renewalPath));
            });
        }

        /// <summary>Runs <paramref name="check"/> on an installation with the main administrator and one member, with the
        /// Users page's delete of that member, which answers whether the account is gone.</summary>
        private static async Task DeleteMemberAsync(Func<SignInModeScene, Guid, Func<Task<bool>>, Task> check)
        {
            await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
            (UserSession owner, Guid memberId) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(installation);
            await check(installation, memberId, async () =>
            {
                await installation.Controller<AccountsController>(owner).DeleteAccountAsync(memberId);
                await using AppDbContext read = await installation.Database.Factory.CreateDbContextAsync();
                return !await read.UserAccounts.AnyAsync(account => account.Id == memberId);
            });
        }
    }
}
