using System.Net;
using System.Reflection;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class RefusedLoginInRefusedFolderTests
{
    private const string ApprovedXboxTokenBody = """{"access_token":"access-token","refresh_token":"shared-refresh"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EpicRefusedLoginWithFailingDeleteDropsSignInAndKeepsRefusalAsync(bool unauthorized)
    {
        string root = Path.Combine(Path.GetTempPath(), "epic-refused-delete-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AuthCredentialFormatTests.TempDirPathResolver paths = new(root);
            ApiKeyService keys = new(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            SecureStateEncryptionService encryption = new(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            RotationProcessSignOutFailureTests.EpicStorageRefusingDeletes storage = new(paths, encryption);
            IntegrationCaller owner = new(Guid.NewGuid(), Guid.NewGuid(), true);
            storage.SaveAuthData(new EpicAuthData
            {
                OwnerAccountId = owner.AccountId,
                RefreshToken = "original",
                DisplayName = "Player",
                AccountId = "epic-account",
                GamesDiscovered = 4,
                LastAuthenticated = DateTime.UtcNow
            });

            using StubHttpMessageHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"errorCode":"errors.com.epicgames.account.invalid_refresh_token"}""",
                    Encoding.UTF8,
                    "application/json")
            }));
            using HttpClient http = new(handler);
            ISignalRNotificationService notifications =
                DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
            TestDbContextFactory databases = new(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"epic_refused_delete_{Guid.NewGuid():N}").Options);
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton<IHostApplicationLifetime>(new OperationRepairTests.HostLifetime())
                .BuildServiceProvider();
            using EpicMappingService service = new(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
                storage,
                notifications,
                databases,
                DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>());

            DepotImportTests.Set(service, "_isAuthenticated", true);
            DepotImportTests.Set(service, "_loginUnchecked", true);
            DepotImportTests.Set(service, "_displayName", "Player");
            DepotImportTests.Set(service, "_gamesDiscovered", 4);

            storage.DeleteFailure = unauthorized
                ? new UnauthorizedAccessException("Injected unauthorized delete failure")
                : new IOException("Injected delete failure");

            ValidationException refusal = await Assert.ThrowsAsync<ValidationException>(
                () => service.CreatePrefillRefreshTokenAsync(owner.AccountId));
            Assert.Equal("errors.epic.refreshRejected", refusal.StageKey);

            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (!recorder.Invocations.Any(call =>
                       call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
                       && call.Args.Length > 0
                       && Equals(call.Args[0], SignalREvents.EpicAuthStatusChanged))
                   && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            Assert.False(service.IsAuthenticated);
            Assert.False(service.GetAuthStatus(owner).LoginUnchecked);
            Assert.Null(service.DisplayName);
            Assert.Equal(0, service.GamesDiscovered);
            Assert.Contains(
                recorder.Invocations,
                call => call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
                        && call.Args.Length > 0
                        && Equals(call.Args[0], SignalREvents.EpicAuthStatusChanged));
            Assert.Equal("original", storage.GetAuthData().RefreshToken);

            // Once deletes succeed again, the next refusal removes the stored login.
            storage.DeleteFailure = null;
            await Assert.ThrowsAsync<ValidationException>(
                () => service.CreatePrefillRefreshTokenAsync(owner.AccountId));
            Assert.Null(storage.GetAuthData().RefreshToken);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("reconnect", false)]
    [InlineData("reconnect", true)]
    [InlineData("refresh", false)]
    [InlineData("refresh", true)]
    public async Task XboxRefusedLoginWithFailingDeleteDropsSignInAndKeepsRefusalAsync(string place, bool unauthorized)
    {
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        string deviceKey = signer.ExportPkcs8Base64();
        IntegrationCaller owner = new(Guid.NewGuid(), Guid.NewGuid(), true);

        using HttpMessageInvoker inner = new(new XboxScheduledRefreshProgressTests.StubDeviceCodeHandler
        {
            TokenBody = ApprovedXboxTokenBody,
            CompleteHarvest = true
        });
        using StubHttpMessageHandler authHandler = new(async (HttpRequestMessage request, CancellationToken cancellationToken) =>
        {
            if (request.RequestUri!.ToString() == XboxAuthConstants.TokenUrl)
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json")
                    };
                }
            }

            return await inner.SendAsync(request, cancellationToken);
        });
        using StubHttpMessageHandler catalogHandler = new((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"Products":[]}""")));

        RotationProcessSignOutFailureTests.XboxStorageRefusingDeletes? storage = null;
        using XboxScheduledRefreshProgressTests.Harness harness = new(
            catalogHandler,
            authHandler,
            createStorage: (IPathResolver paths, SecureStateEncryptionService encryption) =>
            {
                storage = new RotationProcessSignOutFailureTests.XboxStorageRefusingDeletes(paths, encryption);
                return storage;
            });

        harness.AuthStorage.SaveAuthData(new XboxAuthData
        {
            OwnerAccountId = owner.AccountId,
            RefreshToken = "original",
            DeviceKeyPkcs8 = deviceKey,
            DisplayName = "Player",
            Xuid = "xuid",
            GamesDiscovered = 1,
            LastAuthenticated = DateTime.UtcNow
        });
        DepotImportTests.Set(harness.Service, "_isAuthenticated", place == "refresh");
        DepotImportTests.Set(harness.Service, "_loginUnchecked", true);
        DepotImportTests.Set(harness.Service, "_displayName", "Player");
        DepotImportTests.Set(harness.Service, "_xuid", "xuid");
        DepotImportTests.Set(harness.Service, "_gamesDiscovered", 1);

        storage!.DeleteFailure = unauthorized
            ? new UnauthorizedAccessException("Injected unauthorized delete failure")
            : new IOException("Injected delete failure");

        Task run = place == "refresh"
            ? harness.Service.RefreshNowAsync()
            : (Task)typeof(XboxCatalogMappingService)
                .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(harness.Service, null)!;
        await run.WaitAsync(TimeSpan.FromSeconds(20));

        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (harness.Notifications.EventsFor(SignalREvents.XboxAuthStatusChanged).Count == 0
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.False(harness.Service.IsAuthenticated);
        Assert.False(harness.Service.GetAuthStatus().IsAuthenticated);
        Assert.False(harness.Service.GetAuthStatus().LoginUnchecked);
        Assert.Null(harness.Service.DisplayName);
        Assert.Null(harness.Service.Xuid);
        Assert.Equal(0, harness.Service.GamesDiscovered);
        Assert.NotEmpty(harness.Notifications.EventsFor(SignalREvents.XboxAuthStatusChanged));
        Assert.Equal("original", harness.AuthStorage.GetAuthData().RefreshToken);

        if (place == "refresh")
        {
            XboxScheduledRefreshProgressTests.ProgressSnapshot terminal = Assert.Single(
                harness.Notifications.XboxLifecycleEvents(),
                snapshot => snapshot.IsTerminal);
            Assert.Equal(OperationStatus.Failed, terminal.Status);
            Assert.Equal("errors.integration.reauthenticationRequired", terminal.StageKey);
        }

        // Once deletes succeed again, the next refusal removes the stored login.
        storage.DeleteFailure = null;
        Task retry = (Task)typeof(XboxCatalogMappingService)
            .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(harness.Service, null)!;
        await retry.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(harness.AuthStorage.GetAuthData().RefreshToken);
    }
}
