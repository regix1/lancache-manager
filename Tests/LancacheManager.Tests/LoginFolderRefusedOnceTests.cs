using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A login folder the app cannot enter for a moment is not a folder with no login. Once it opens again, the saved
/// Steam, Epic or Xbox login still belongs to its account, so a sign-in of another account does not write over it, and
/// a sign-out that could not reach the file does not end as done. A store with no file or no folder still answers with
/// no login.
///
/// The refused folder is a link to itself: every open below it fails with "too many levels of symbolic links", and
/// File.Exists answers false for every file in it, as it does for a folder the app has no rights on. Creating a link
/// needs no privilege off Windows, and the suite runs there.
/// </summary>
public sealed class LoginFolderRefusedOnceTests : IDisposable
{
    private const string SavedToken = "saved-token";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-login-folder-refused-" + Guid.NewGuid().ToString("N"));
    private readonly IntegrationCaller _owner = new(Guid.NewGuid(), Guid.NewGuid(), true);
    private readonly IntegrationCaller _other = new(Guid.NewGuid(), Guid.NewGuid(), true);

    public enum LoginAction
    {
        SignInOfAnotherAccount,
        SignOut
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(typeof(SteamAuthStorageService), LoginAction.SignInOfAnotherAccount)]
    [InlineData(typeof(SteamAuthStorageService), LoginAction.SignOut)]
    [InlineData(typeof(EpicAuthStorageService), LoginAction.SignInOfAnotherAccount)]
    [InlineData(typeof(EpicAuthStorageService), LoginAction.SignOut)]
    [InlineData(typeof(XboxAuthStorageService), LoginAction.SignInOfAnotherAccount)]
    [InlineData(typeof(XboxAuthStorageService), LoginAction.SignOut)]
    public async Task ALoginFolderRefusedOnceKeepsTheSavedLoginAsync(Type store, LoginAction action)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        if (store == typeof(SteamAuthStorageService))
        {
            await CheckAsync(
                action,
                (paths, encryption) => new SteamAuthStorageService(NullLogger<SteamAuthStorageService>.Instance, paths, encryption),
                (account, token) => new SteamAuthData { OwnerAccountId = account, Mode = "authenticated", RefreshToken = token },
                auth => auth.RefreshToken);
        }
        else if (store == typeof(EpicAuthStorageService))
        {
            await CheckAsync(
                action,
                (paths, encryption) => new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption),
                (account, token) => new EpicAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken);
        }
        else
        {
            await CheckAsync(
                action,
                (paths, encryption) => new XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption),
                (account, token) => new XboxAuthData { OwnerAccountId = account, RefreshToken = token },
                auth => auth.RefreshToken);
        }
    }

    [Fact]
    public void EveryLoginStoreIsChecked()
    {
        IEnumerable<string> stores = typeof(AuthFileStorageServiceBase<,>).Assembly.GetTypes()
            .Where(type => type.BaseType is { IsGenericType: true } parent
                && parent.GetGenericTypeDefinition() == typeof(AuthFileStorageServiceBase<,>))
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            [nameof(EpicAuthStorageService), nameof(SteamAuthStorageService), nameof(XboxAuthStorageService)], stores);
    }

    private async Task CheckAsync<TAuth, TPersisted>(
        LoginAction action,
        Func<IPathResolver, SecureStateEncryptionService, AuthFileStorageServiceBase<TAuth, TPersisted>> create,
        Func<Guid, string, TAuth> login,
        Func<TAuth, string?> token)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        var wrong = new List<string>();
        // For a sign-in: it begins while the folder is refused, or after it opened again. For a sign-out: the store
        // read the login before the folder was refused, or never.
        foreach (bool early in new[] { true, false })
        {
            string install = Path.Combine(_root, early ? "early" : "late");
            (IPathResolver paths, SecureStateEncryptionService encryption, _) = OperationRepairTests.StateParts(install);
            AuthFileStorageServiceBase<TAuth, TPersisted> NewStore() => create(paths, encryption);

            Assert.Null(token(NewStore().GetAuthData()));
            AuthFileStorageServiceBase<TAuth, TPersisted> noFolder = NewStore();
            Directory.Delete(noFolder.GetAuthDirectory(), recursive: true);
            Assert.Null(token(noFolder.GetAuthData()));

            NewStore().SaveAuthData(login(_owner.AccountId!.Value, SavedToken));
            Assert.Equal(SavedToken, token(NewStore().GetAuthData()));

            AuthFileStorageServiceBase<TAuth, TPersisted> started = NewStore();
            if (action == LoginAction.SignOut)
            {
                if (early)
                {
                    _ = started.GetAuthData();
                }

                RefuseFolder(started);
                Exception? refusal = await Record.ExceptionAsync(async () =>
                {
                    await using IntegrationLease release = await started.BeginIntegrationReleaseAsync(_owner);
                    started.CompleteIntegrationRelease(release);
                });
                OpenFolder(started);

                if (refusal is null && token(NewStore().GetAuthData()) is not null)
                {
                    wrong.Add($"the sign-out (login read before the refusal: {early}) ended as done, and the saved login "
                        + "is still on disk and signs in again at the next start");
                }
                continue;
            }

            RefuseFolder(started);
            _ = Record.Exception(() => started.GetIntegrationAccess(_other));
            IntegrationLogin? attempt = early ? await BeginAsync(started) : null;
            OpenFolder(started);
            attempt ??= await BeginAsync(started);
            if (attempt is not null)
            {
                _ = Record.Exception(() => started.CompleteIntegrationLogin(attempt, login(_other.AccountId!.Value, "other-token")));
            }

            string? kept = token(NewStore().GetAuthData());
            if (kept != SavedToken)
            {
                wrong.Add($"the folder opened again (sign-in began while it was refused: {early}), and the sign-in of another "
                    + $"account wrote over the saved login: the file holds '{kept}' instead of '{SavedToken}'");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    private async Task<IntegrationLogin?> BeginAsync<TAuth, TPersisted>(AuthFileStorageServiceBase<TAuth, TPersisted> store)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        IntegrationLogin? attempt = null;
        _ = await Record.ExceptionAsync(async () => attempt = await store.BeginIntegrationLoginAsync(_other));
        return attempt;
    }

    private static void RefuseFolder<TAuth, TPersisted>(AuthFileStorageServiceBase<TAuth, TPersisted> store)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        string folder = store.GetAuthDirectory();
        Directory.Move(folder, folder + ".moved");
        Directory.CreateSymbolicLink(folder, folder);

        Assert.False(File.Exists(store.GetCredentialsFilePath()), "the refused file reads as present, so this case proves nothing");
        Exception? refusal = Record.Exception(() => File.ReadAllText(store.GetCredentialsFilePath()));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"the folder reads as missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");
    }

    private static void OpenFolder<TAuth, TPersisted>(AuthFileStorageServiceBase<TAuth, TPersisted> store)
        where TAuth : class, new()
        where TPersisted : class, new()
    {
        string folder = store.GetAuthDirectory();
        File.Delete(folder);
        Directory.Move(folder + ".moved", folder);
    }
}
