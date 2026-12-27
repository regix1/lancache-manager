using System.Net;
using System.Reflection;
using System.Text;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class XboxRenewalRefusalAfterCountWriteTests
{
    private const string ApprovedTokenBody = """{"access_token":"access-token","refresh_token":"shared-refresh"}""";

    [Theory]
    [InlineData("reconnect")]
    [InlineData("refresh")]
    public async Task RefusedRenewalAfterCountWriteInvalidatesSavedLoginAsync(string place)
    {
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        string deviceKey = signer.ExportPkcs8Base64();
        IntegrationCaller owner = new(Guid.NewGuid(), Guid.NewGuid(), true);
        TaskCompletionSource refreshReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HttpMessageInvoker inner = new(new XboxScheduledRefreshProgressTests.StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true
        });
        using StubHttpMessageHandler authHandler = new(async (HttpRequestMessage request, CancellationToken cancellationToken) =>
        {
            if (request.RequestUri!.ToString() == XboxAuthConstants.TokenUrl)
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    refreshReached.TrySetResult();
                    // TaskCompletionSource.Task takes no token.
                    await releaseRefresh.Task.WaitAsync(cancellationToken);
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

        Func<string?>? readStored = null;
        using XboxScheduledRefreshProgressTests.Harness harness = new(
            catalogHandler,
            authHandler,
            createStorage: (IPathResolver paths, SecureStateEncryptionService encryption) =>
            {
                readStored = () => new XboxAuthStorageService(
                    NullLogger<XboxAuthStorageService>.Instance, paths, encryption).GetAuthData().RefreshToken;
                return new XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption);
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
        DepotImportTests.Set(harness.Service, "_displayName", "Player");
        DepotImportTests.Set(harness.Service, "_xuid", "xuid");
        DepotImportTests.Set(harness.Service, "_gamesDiscovered", 1);

        try
        {
            Task run = place == "refresh"
                ? harness.Service.RefreshNowAsync()
                : (Task)typeof(XboxCatalogMappingService)
                    .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(harness.Service, null)!;

            await refreshReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            harness.AuthStorage.UpdateAuthData(
                stored => stored.GamesDiscovered = 7,
                expectedReleaseVersion: harness.AuthStorage.IntegrationReleaseVersion);
            releaseRefresh.TrySetResult();

            await run.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            releaseRefresh.TrySetResult();
        }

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
        Assert.Null(harness.AuthStorage.GetAuthData().RefreshToken);
        Assert.Null(harness.AuthStorage.GetAuthData().Xuid);
        Assert.NotNull(readStored);
        Assert.Null(readStored!());
        Assert.NotEmpty(harness.Notifications.EventsFor(SignalREvents.XboxAuthStatusChanged));

        if (place == "refresh")
        {
            XboxScheduledRefreshProgressTests.ProgressSnapshot terminal = Assert.Single(
                harness.Notifications.XboxLifecycleEvents(),
                snapshot => snapshot.IsTerminal);
            Assert.Equal(OperationStatus.Failed, terminal.Status);
            Assert.Equal("errors.integration.reauthenticationRequired", terminal.StageKey);
        }
    }
}
