using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// What a person and the start of the app see while the saved Epic login cannot be read: each request names the reason,
/// nothing is written over the login, and the app starts without Epic.
///
/// A folder in place of the login file refuses each read of it with an access error, on each system and for each user,
/// while File.Exists answers false, as for a folder the app may not enter.
/// </summary>
public sealed class RefusedLoginFolderTests : IDisposable
{
    private const string UnreadableKey = "errors.integration.loginFileUnreadable";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-refused-login-folder-" + Guid.NewGuid().ToString("N"));
    private readonly IntegrationCaller _owner = new(Guid.NewGuid(), Guid.NewGuid(), true);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task StatusSignInAndSignOutNameTheUnreadableLoginAndKeepItAsync()
    {
        EpicAuthStorageService store = NewStoreWithARefusedLogin(out string loginPath);

        ServiceUnavailableException status = Assert.Throws<ServiceUnavailableException>(() => store.GetIntegrationAccess(_owner));
        ServiceUnavailableException signIn = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => store.BeginIntegrationLoginAsync(_owner));
        ServiceUnavailableException signOut = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => store.BeginIntegrationReleaseAsync(_owner));
        Assert.All([status, signIn, signOut], refusal => Assert.Equal(UnreadableKey, refusal.StageKey));

        Directory.Delete(loginPath);
        File.Move(loginPath + ".moved", loginPath);
        Assert.Equal("saved-token", store.GetAuthData().RefreshToken);
        Assert.True(store.GetIntegrationAccess(_owner).CanLogout);
    }

    [Fact]
    public void ASignOutWithNoLoginFolderSucceeds()
    {
        Directory.CreateDirectory(_root);
        EpicAuthStorageService store = NewStore();
        Directory.Delete(store.GetAuthDirectory(), recursive: true);

        store.ClearAuthData();

        Assert.Null(store.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task TheAppStartsWhileTheEpicLoginCannotBeReadAsync()
    {
        EpicAuthStorageService store = NewStoreWithARefusedLogin(out _);
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"epic_refused_login_{Guid.NewGuid():N}")
            .Options;
        using HttpClient http = new();
        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using EpicMappingService service = new(
            NullLogger<EpicMappingService>.Instance,
            new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
            store,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new TestDbContextFactory(options),
            DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
            services.GetRequiredService<IServiceScopeFactory>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>());

        // The host's start calls this and ends when it throws.
        MethodInfo initialize = typeof(EpicMappingService)
            .GetMethod("InitializeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Exception? stopped = await Record.ExceptionAsync(() => (Task)initialize.Invoke(service, [CancellationToken.None])!);

        Assert.True(stopped is null, $"one Epic login that cannot be read ends the start of the whole app: {stopped}");
        TaskCompletionSource<bool> reconnect =
            (TaskCompletionSource<bool>)CacheScanGateHarness.GetField(service, "_startupAutoReconnectCompleted")!;
        Assert.True(reconnect.Task.IsCompleted, "whoever waits for the Epic reconnect at the start waits forever");
    }

    private EpicAuthStorageService NewStoreWithARefusedLogin(out string loginPath)
    {
        Directory.CreateDirectory(_root);
        NewStore().SaveAuthData(new EpicAuthData { OwnerAccountId = _owner.AccountId, RefreshToken = "saved-token" });
        EpicAuthStorageService store = NewStore();
        loginPath = store.GetCredentialsFilePath();
        File.Move(loginPath, loginPath + ".moved");
        Directory.CreateDirectory(loginPath);
        return store;
    }

    private EpicAuthStorageService NewStore()
    {
        (IPathResolver paths, SecureStateEncryptionService encryption, _) = OperationRepairTests.StateParts(_root);
        return new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
    }
}
