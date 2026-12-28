using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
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

/// <summary>
/// The scheduled refresh's count write and the image refresh's token write change only their own fields of the
/// stored login, and neither re-creates a login that a logout cleared.
/// </summary>
public sealed class EpicTokenWriteTests
{
    private const string OneAsset =
        """[{"appName":"A","buildVersion":"1","catalogItemId":"ca","namespace":"na"}]""";

    [Fact]
    public async Task AScheduledRefreshStoresItsGamesCountAndKeepsATokenSavedDuringTheMappingAsync()
    {
        Rig? rig = null;
        rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/catalog/api/", StringComparison.Ordinal))
            {
                rig!.Storage.SaveAuthData(new EpicAuthData
                {
                    RefreshToken = "rotated-during-mapping",
                    DisplayName = "owner",
                    AccountId = "acct-A"
                }, saveSavedLogin: false);
            }
        });
        using var owned = rig;

        var run = await rig.RunScheduledRefreshAsync();

        Assert.Equal("completed", run.Status);
        var stored = rig.Storage.GetAuthData();
        Assert.Equal(1, stored.GamesDiscovered);
        Assert.Equal("rotated-during-mapping", stored.RefreshToken);
        Assert.Equal(1, rig.Service.GamesDiscovered);
        Assert.Equal(1, rig.State.LastCollectionWrites);
    }

    [Fact]
    public async Task AScheduledRefreshWhileAPrefillHoldsItsLeaseStillStoresItsCountAndEndsCompletedAsync()
    {
        using var rig = new Rig(OneAsset, tokenExpired: false);
        await using var lease = await rig.Storage.AcquireIntegrationLoginAsync(new IntegrationCaller(null, null, false));

        var run = await rig.RunScheduledRefreshAsync();

        Assert.Equal("completed", run.Status);
        var stored = rig.Storage.GetAuthData();
        Assert.Equal(1, stored.GamesDiscovered);
        Assert.NotNull(stored.LastAuthenticated);
    }

    [Fact]
    public async Task ALogoutDuringAScheduledRefreshLeavesNoCountNoCollectionTimeAndNoStoredLoginAsync()
    {
        Rig? rig = null;
        rig = new Rig(OneAsset, tokenExpired: false, onFirstDbContext: () =>
            Task.Run(() => rig!.Service.LogoutAsync()));
        using var owned = rig;

        var run = await rig.RunScheduledRefreshAsync();

        Assert.NotEqual("completed", run.Status);
        Assert.Null(rig.Service.LastCollectionUtc);
        Assert.Equal(0, rig.Service.GamesDiscovered);
        Assert.Equal(0, rig.State.LastCollectionWrites);
        Assert.True(string.IsNullOrEmpty(rig.Storage.GetAuthData().RefreshToken));
        Assert.Equal(0, rig.Storage.GetAuthData().GamesDiscovered);
    }

    [Fact]
    public async Task AnImageRefreshKeepsACountStoredDuringItsTokenCallAsync()
    {
        Rig? rig = null;
        rig = new Rig("[]", tokenExpired: true, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                rig!.Storage.UpdateAuthData(auth => auth.GamesDiscovered = 7, saveSavedLogin: false);
            }
        });
        using var owned = rig;

        var updated = await rig.Service.RefreshImagesAsync();

        Assert.Equal(0, updated);
        var stored = rig.Storage.GetAuthData();
        Assert.Equal(7, stored.GamesDiscovered);
        Assert.Equal("rotated", stored.RefreshToken);
    }

    [Fact]
    public async Task AnImageRefreshDoesNotOverwriteASignInAsAnotherAccountMadeDuringItsTokenCallAsync()
    {
        Rig? rig = null;
        rig = new Rig("[]", tokenExpired: true, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                rig!.Storage.SaveAuthData(new EpicAuthData
                {
                    RefreshToken = "b-refresh",
                    DisplayName = "B",
                    AccountId = "acct-B"
                });
                rig.SetCurrentTokens(new EpicOAuthTokens
                {
                    AccessToken = "b-access",
                    RefreshToken = "b-refresh",
                    DisplayName = "B",
                    AccountId = "acct-B",
                    ExpiresAt = DateTime.UtcNow.AddHours(1)
                });
            }
        });
        using var owned = rig;

        var updated = await rig.Service.RefreshImagesAsync();

        Assert.Equal(0, updated);
        var stored = rig.Storage.GetAuthData();
        Assert.Equal("b-refresh", stored.RefreshToken);
        Assert.Equal("acct-B", stored.AccountId);
        Assert.Equal("B", stored.DisplayName);
        var current = rig.GetCurrentTokens()!;
        Assert.Equal("b-refresh", current.RefreshToken);
        Assert.Equal("acct-B", current.AccountId);
        Assert.Equal("B", current.DisplayName);
    }

    [Fact]
    public async Task AnImageRefreshDuringALogoutLeavesNoStoredLoginAsync()
    {
        Rig? rig = null;
        Task? logout = null;
        rig = new Rig("[]", tokenExpired: true, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                // The sign-out waits for the answer to this request, so the request does not wait for the sign-out.
                logout = Task.Run(() => rig!.Service.LogoutAsync());
            }
        });
        using var owned = rig;

        int updated = await rig.Service.RefreshImagesAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(logout);
        await logout.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(0, updated);
        Assert.True(string.IsNullOrEmpty(rig.Storage.GetAuthData().RefreshToken));
        Assert.False(rig.Service.IsAuthenticated);
    }

    [Fact]
    public async Task AnImageRefreshWhoseTokenRequestFailsThrowsSoTheImagePassCanWarnAsync()
    {
        using var rig = new Rig("[]", tokenExpired: true, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection dropped");
            }
        });

        ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(() => rig.Service.RefreshImagesAsync());
        Assert.Equal("errors.http.hostUnreachable", ex.StageKey);
    }

    [Fact]
    public async Task AnImageRefreshWithARefusedTitleStoresTheOtherGamesAndThrowsSoTheImagePassCanWarnAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig();
        rig.Handler.Assets = "[]";
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        rig.Handler.Assets =
            """[{"appName":"A","buildVersion":"1","catalogItemId":"ca","namespace":"na"},{"appName":"B","buildVersion":"1","catalogItemId":"cb","namespace":"nb"}]""";
        rig.Handler.Answer = (request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.StartsWith("/catalog/api/shared/namespace/nb/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RefreshImagesAsync());

        List<EpicGameMapping> stored = await rig.Service.GetAllMappingsAsync();
        Assert.Equal("Title ca", stored.Single(game => game.AppId == "A").Name);
    }

    [Fact]
    public async Task AScheduledRefreshCountsNoFailedStepForAGameEpicHasNoEntryForAsync()
    {
        using var rig = new Rig(OneAsset, tokenExpired: false);

        OperationRun run = await rig.RunScheduledRefreshAsync();

        // The title, the CDN path and the free games all answer 404; only the free-games read is a failed step.
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, Assert.Single(run.Warnings).Context["count"]);
    }

    [Fact]
    public async Task AScheduledRunWhoseSavedLoginIsRefusedEndsFailedNamingTheRefusalAsync()
    {
        using var rig = new Rig(OneAsset, tokenExpired: false, tokenStatus: HttpStatusCode.BadRequest);

        OperationRun run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.epic.refreshRejected", run.FailureReason?.StageKey);
        Assert.False(rig.Service.IsAuthenticated);
        Assert.True(string.IsNullOrEmpty(rig.Storage.GetAuthData().RefreshToken));
    }

    [Fact]
    public async Task AScheduledRefreshKeepsGoingWhenTheSameLoginRotatesItsTokenDuringTheMappingAsync()
    {
        Rig? rig = null;
        rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/catalog/api/", StringComparison.Ordinal))
            {
                rig!.Storage.UpdateAuthData(auth => auth.RefreshToken = "rotated-during-mapping");
            }
        });
        using var owned = rig;

        var run = await rig.RunScheduledRefreshAsync();

        Assert.Equal("completed", run.Status);
        Assert.Equal(1, rig.Storage.GetAuthData().GamesDiscovered);
        Assert.Equal("rotated-during-mapping", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AScheduledRunThatStartsSignedOutRenewsTheSavedLoginAndRefreshesTheCatalogAsync()
    {
        var libraryReads = 0;
        using var rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.ToString().Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref libraryReads);
            }
        });

        var run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("completed", run.Status);
        Assert.True(rig.Service.IsAuthenticated);
        Assert.True(libraryReads > 0, "the catalog refresh never read the library");
        Assert.Equal("rotated", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AScheduledRunWhoseLoginRenewalTimesOutEndsFailedNamingTheHostAsync()
    {
        var libraryReads = 0;
        using var rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                throw StubHttpMessageHandler.UnreachableException(timeout: true, "account-public-service-prod.ol.epicgames.com");
            }
            if (request.RequestUri.ToString().Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref libraryReads);
            }
        });

        OperationRun run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.http.hostUnreachable", run.Error);
        Assert.Equal("errors.http.hostUnreachable", run.FailureReason?.StageKey);
        Assert.Equal("account-public-service-prod.ol.epicgames.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(rig.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.False(rig.Service.IsAuthenticated);
        Assert.Equal(0, libraryReads);
        Assert.Equal("refresh", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AScheduledRunWhoseLoginRenewalHitsDnsFailureEndsFailedNamingTheHostAndKeepsLoginAsync()
    {
        var libraryReads = 0;
        using var rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                throw StubHttpMessageHandler.UnreachableException(timeout: false, "account-public-service-prod.ol.epicgames.com");
            }
            if (request.RequestUri.ToString().Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref libraryReads);
            }
        });

        OperationRun run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.http.hostUnreachable", run.Error);
        Assert.Equal("errors.http.hostUnreachable", run.FailureReason?.StageKey);
        Assert.Equal("account-public-service-prod.ol.epicgames.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(rig.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.False(rig.Service.IsAuthenticated);
        Assert.Equal(0, libraryReads);
        Assert.Equal("refresh", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AScheduledRunWhoseLoginRenewalReturnsServiceUnavailableEndsFailedWithoutSayingSignedOutAsync()
    {
        var libraryReads = 0;
        using var rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.ToString().Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref libraryReads);
            }
        }, tokenStatus: HttpStatusCode.ServiceUnavailable);

        OperationRun run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("failed", run.Status);
        Assert.Equal("signalr.epicMapping.failed", run.Error);
        Assert.Equal("signalr.epicMapping.failed", run.FailureReason?.StageKey);
        Assert.NotEqual("signalr.epicMapping.skippedNotSignedIn", run.Error);
        Assert.False(string.IsNullOrEmpty(run.FailureReason?.Context["errorDetail"]?.ToString()));
        Assert.False(rig.Service.IsAuthenticated);
        Assert.Equal(0, libraryReads);
        Assert.Equal("refresh", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task AScheduledRunWithNoSavedLoginReportsSkippedNotSignedInAsync()
    {
        using var rig = new Rig(OneAsset, tokenExpired: false);
        await rig.Service.LogoutAsync();

        OperationRun run = await rig.RunSignedOutScheduleAsync();

        Assert.Equal("skipped", run.Status);
        Assert.False(rig.Service.IsAuthenticated);
    }

    [Fact]
    public async Task ASignedOutRunWhoseDownloadNamingFailsEndsFailedAndEmitsOperationFailedAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "epic-signed-out-naming-fail", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AuthCredentialFormatTests.TempDirPathResolver paths = new(root);
            ApiKeyService keys = new(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            SecureStateEncryptionService encryption = new(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            EpicAuthStorageService storage = new(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            UnifiedOperationTracker tracker = new(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton<IOperationConflictChecker>(
                    OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance))
                .BuildServiceProvider();
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
            ThrowingDbContextFactory dbContexts = new();
            using HttpClient http = new();
            using EpicMappingService service = new(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
                storage,
                notifications,
                dbContexts,
                tracker,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>());

            MethodInfo initialize = typeof(EpicMappingService)
                .GetMethod("InitializeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo executeWork = typeof(EpicMappingService)
                .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            using CancellationTokenSource limit = new();
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            await (Task)initialize.Invoke(service, [limit.Token])!;
            await (Task)executeWork.Invoke(service, [limit.Token])!;

            Assert.True(dbContexts.Calls > 0);
            OperationRun run = Assert.Single(tracker.GetRuns().Runs);
            Assert.Equal("failed", run.Status);
            Assert.Equal("signalr.epicMapping.failed", run.Error);
            Assert.Equal("signalr.epicMapping.failed", run.FailureReason?.StageKey);

            (string Method, object?[] Args) failedCall = Assert.Single(
                recorder.Invocations,
                call => call.Method == nameof(ISignalRNotificationService.NotifyOperationFailedAsync)
                    && (string?)call.Args[0] == SignalREvents.EpicMappingComplete);
            JsonElement complete = JsonSerializer.SerializeToElement(
                failedCall.Args[1],
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.False(complete.GetProperty("success").GetBoolean());
            Assert.False(complete.TryGetProperty("skipped", out JsonElement skippedElement) && skippedElement.GetBoolean());
            Assert.Equal("signalr.epicMapping.failed", complete.GetProperty("stageKey").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScheduledRefreshOfASignedInAccountWhoseLibraryHostIsUnreachableEndsFailedNamingTheHostAndKeepsLoginAsync(bool timeout)
    {
        using var rig = new Rig(OneAsset, tokenExpired: false, onRequest: request =>
        {
            if (request.RequestUri!.ToString().Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                throw StubHttpMessageHandler.UnreachableException(timeout, "launcher-public-service-prod06.ol.epicgames.com");
            }
        });

        OperationRun run = await rig.RunScheduledRefreshAsync();

        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.http.hostUnreachable", run.Error);
        Assert.Equal("errors.http.hostUnreachable", run.FailureReason?.StageKey);
        Assert.Equal("launcher-public-service-prod06.ol.epicgames.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(rig.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.Equal("refresh", rig.Storage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task APrefillTokenRequestRefusedBecauseASignInStartedWhileItWaitedReleasesTheSessionLockAsync()
    {
        using var rig = new Rig(OneAsset, tokenExpired: false);
        await using var lease = await rig.Storage.AcquireIntegrationLoginAsync(new IntegrationCaller(null, null, false));
        var sessionLock = (SemaphoreSlim)typeof(EpicMappingService)
            .GetField("_sessionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Service)!;
        var processingLogin = typeof(EpicMappingService)
            .GetField("_processingLogin", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await sessionLock.WaitAsync();
        var request = rig.Service.CreatePrefillRefreshTokenAsync(null, lease: lease);
        Assert.False(request.IsCompleted);
        processingLogin.SetValue(rig.Service, new IntegrationLogin(
            Guid.NewGuid(), 1, null, null, DateTime.UtcNow.AddMinutes(15), true, false));
        sessionLock.Release();

        var refused = await Assert.ThrowsAsync<ConflictException>(() => request);
        Assert.Equal("errors.integration.loginInProgress", refused.StageKey);
        Assert.True(await sessionLock.WaitAsync(TimeSpan.FromSeconds(5)), "the refused request kept the session lock");
        sessionLock.Release();
    }

    [Fact]
    public async Task AScheduledRefreshWhoseCollectionTimeCannotBeStoredEndsFailedAndKeepsTheStoredTimeAndCountAsync()
    {
        using var rig = new EpicSignInMappingTests.Rig(r => r.Fixture.State);
        rig.Handler.Assets = "[]";
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        DateTime? collectedAt = rig.Fixture.State.GetEpicMappingCollectedAt();
        Assert.NotNull(collectedAt);
        rig.Handler.Assets = OneAsset;
        rig.Fixture.State.FailWrites = true;

        Assert.True(rig.Service.TryStartRefresh());
        await (Task)typeof(EpicMappingService)
            .GetField("_currentRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Service)!;

        OperationRun run = rig.Tracker.GetRuns().Runs.OrderBy(entry => entry.StartedAt).Last();
        Assert.Equal("failed", run.Status);
        Assert.Equal("errors.state.saveFailed", run.Error);
        Assert.Equal(collectedAt, rig.Fixture.State.GetEpicMappingCollectedAt());
        Assert.Equal(collectedAt, rig.Service.LastCollectionUtc);
        Assert.Equal(0, rig.Fixture.Epic.GetAuthData().GamesDiscovered);
        Assert.Equal(0, rig.Service.GamesDiscovered);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("container")]
    [InlineData("reconnect")]
    [InlineData("pictures")]
    public async Task ACancelDuringARenewalStoresTheNewLoginAndThenEndsTheRunAsCanceledAsync(string place)
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = NewSignal();
        using var cancel = new CancellationTokenSource();
        Task<string> run = rig.RunAsync(place, cancel.Token);
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);

        await cancel.CancelAsync();
        rig.Handler.Hold.TrySetResult();

        Assert.Equal("canceled", await run.WaitAsync(RenewalRig.Limit));
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal("renewed-1", rig.CurrentTokens?.RefreshToken);
        await rig.AssertLoginIsFreeAsync();
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("container")]
    [InlineData("reconnect")]
    [InlineData("pictures")]
    public async Task ARenewalWithoutAnAnswerEndsByTheClientsLimitAndGivesTheLoginBackAsync(string place)
    {
        using var rig = new RenewalRig(httpTimeout: TimeSpan.FromMilliseconds(500));
        rig.Handler.Hold = NewSignal();

        Assert.Equal("failed", await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Equal("original", rig.StoredToken());
        await rig.AssertLoginIsFreeAsync();
    }

    [Theory]
    [InlineData("refresh", false)]
    [InlineData("refresh", true)]
    [InlineData("container", false)]
    [InlineData("container", true)]
    [InlineData("reconnect", false)]
    [InlineData("reconnect", true)]
    [InlineData("pictures", false)]
    [InlineData("pictures", true)]
    public async Task ARenewalWhoseSaveFailsKeepsTheNewLoginInForceUntilTheNextSaveWritesItAsync(string place, bool accountCopy)
    {
        using var rig = new RenewalRig();
        rig.Storage.FailNextSave(accountCopy);

        // The main file holds the login, so a failed copy fails nothing.
        Assert.Equal(accountCopy ? "completed" : "failed", await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.True(rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
        Assert.Equal("renewed-1", rig.CurrentTokens?.RefreshToken);
        Assert.Equal("renewed-1", rig.Storage.GetAuthData().RefreshToken);
        // The account's own copy is written after the main file.
        Assert.Equal(accountCopy ? "renewed-1" : "original", rig.StoredToken());
        if (place == "reconnect") Assert.True(rig.StatusEvents > 0, "the reconnect sent no status event");

        // The next run needs a token and uses the kept one, and its own save writes it.
        Assert.Equal("completed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));
        Assert.Equal(["original"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
    }

    [Theory]
    [InlineData("refresh", false, "canceled")]
    [InlineData("refresh", true, "canceled")]
    [InlineData("container", false, "canceled")]
    [InlineData("container", true, "canceled")]
    [InlineData("reconnect", false, "completed")]
    [InlineData("reconnect", true, "completed")]
    [InlineData("pictures", false, "completed")]
    [InlineData("pictures", true, "completed")]
    public async Task ALoginThatIsRemovedOrReplacedDuringItsRenewalGetsNothingFromTheAnswerAsync(
        string place, bool otherAccount, string expectedEnd)
    {
        using var rig = new RenewalRig();
        rig.Handler.OnRenewal = () =>
        {
            if (otherAccount)
                rig.Storage.SaveAuthData(new EpicAuthData { OwnerAccountId = rig.Owner.AccountId, RefreshToken = "other", AccountId = "acct-B" });
            else
                rig.Storage.ClearAuthData();
        };

        Assert.Equal(expectedEnd, await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Equal(otherAccount ? "other" : null, rig.StoredToken());
        Assert.NotEqual("renewed-1", rig.CurrentTokens?.RefreshToken);
        await rig.AssertLoginIsFreeAsync();
    }

    /// <summary>The stop is the host's: it announces the end first and then stops the service on its own token.</summary>
    [Theory]
    [InlineData("refresh", true)]
    [InlineData("refresh", false)]
    [InlineData("pictures", true)]
    [InlineData("pictures", false)]
    public async Task AStopOfTheAppWaitsAtMostFiveSecondsForARenewalAsync(string place, bool answered)
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = NewSignal();
        Task<string> run;
        if (place == "refresh")
        {
            await rig.Service.StartAsync(CancellationToken.None);
            run = rig.RefreshEndsAsync();
        }
        else
        {
            run = rig.RunAsync(place);
        }
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);
        using var host = new CancellationTokenSource();
        host.CancelAfter(TimeSpan.FromSeconds(30));
        Stopwatch clock = Stopwatch.StartNew();

        rig.Lifetime.StopApplication();
        Task stop = rig.Service.StopAsync(host.Token);
        if (answered)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.False(stop.IsCompleted, "the service stopped without waiting for the answer");
            rig.Handler.Hold.TrySetResult();
        }
        await stop.WaitAsync(RenewalRig.Limit);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(9), $"the stop took {clock.Elapsed}");
        Assert.False(host.IsCancellationRequested);
        Assert.Equal(answered ? "renewed-1" : "original", rig.StoredToken());
        string end = await run.WaitAsync(RenewalRig.Limit);
        // Nothing cancels the picture refresh itself, so an answer that came in time lets it go on.
        Assert.Equal(answered && place == "pictures" ? "completed" : "canceled", end);
    }

    [Fact]
    public async Task ARefreshThatWaitsForAContainerSaysSoAndSendsTheTokenTheContainerLeftAsync()
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Task<string> run = rig.RunAsync("refresh");
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => rig.Stages.Contains(WaitingStage));
        Assert.Equal(0, rig.Progress.Single(sent => sent.StageKey == WaitingStage).PercentComplete);
        Assert.Empty(rig.Handler.SentTokens);

        Assert.NotNull(rig.Storage.TryUpdateAuth(
            rig.Storage.GetIntegrationSnapshot().Version, auth => auth.RefreshToken = "left-by-container", null, container));
        await container.DisposeAsync();

        Assert.Equal("completed", await run.WaitAsync(RenewalRig.Limit));
        Assert.Equal(["left-by-container"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(1, rig.Storage.GetAuthData().GamesDiscovered);
        Assert.Equal(
            [WaitingStage, "signalr.epicMapping.starting", "signalr.epicMapping.fetchingGames"],
            rig.Stages.Take(3));
    }

    [Fact]
    public async Task ARefreshThatWaitedForAContainersOwnRenewalUsesItsTokenAsync()
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Task<string> run = rig.RunAsync("refresh");
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => rig.Stages.Contains(WaitingStage));

        await rig.Service.CreatePrefillRefreshTokenAsync(rig.Owner.AccountId, container);
        await container.DisposeAsync();

        Assert.Equal("completed", await run.WaitAsync(RenewalRig.Limit));
        Assert.Equal(["original"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
    }

    /// <summary>The refresh renewed the login itself, and a container stores its new token while the refresh looks who is signed in.</summary>
    [Fact]
    public async Task ARunningRefreshGoesOnWhenAContainerStoresItsTokenBesideItsCheckOfTheLoginAsync()
    {
        using var rig = new RenewalRig();
        rig.Handler.OnLibrary = () =>
        {
            rig.Storage.SaveBesideNextRead(auth => auth.RefreshToken = "left-by-container");
            return Task.CompletedTask;
        };

        Assert.Equal("completed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));

        await rig.Storage.SavedBesideRead.WaitAsync(RenewalRig.Limit);
        Assert.Equal("left-by-container", rig.StoredToken());
        Assert.Equal(1, rig.Storage.GetAuthData().GamesDiscovered);
    }

    [Fact]
    public async Task AContainerThatAsksDuringARenewalWaitsAndGetsTheNewLoginWhileTheStatusAnswersAtOnceAsync()
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = NewSignal();
        Task<string> run = rig.RunAsync("refresh");
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);

        Task<IntegrationLease> container = rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Assert.False(container.IsCompleted);
        EpicMappingAuthStatus status = await Task.Run(() => rig.Service.GetAuthStatus(rig.Owner)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(status.IsAuthenticated);
        rig.Handler.Hold.TrySetResult();

        await using (IntegrationLease lease = await container.WaitAsync(RenewalRig.Limit))
            Assert.Equal("renewed-1", rig.Storage.GetIntegrationLogin(lease).RefreshToken);
        Assert.Equal("completed", await run.WaitAsync(RenewalRig.Limit));
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("reconnect")]
    [InlineData("pictures")]
    public async Task ACancelEndsTheWaitForTheLoginAsync(string place)
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        using var cancel = new CancellationTokenSource();
        Task<string> run = rig.RunAsync(place, cancel.Token);
        if (place == "refresh") await CacheScanDetectionPhaseTests.WaitUntilAsync(() => rig.Stages.Contains(WaitingStage));
        else await Task.Delay(200);
        Assert.False(run.IsCompleted);

        await cancel.CancelAsync();

        Assert.Equal("canceled", await run.WaitAsync(RenewalRig.Limit));
        Assert.Empty(rig.Handler.SentTokens);
        await container.DisposeAsync();
        await rig.AssertLoginIsFreeAsync();
    }

    [Theory]
    [InlineData("refresh", "canceled")]
    [InlineData("reconnect", "completed")]
    [InlineData("pictures", "failed")]
    public async Task NoTokenIsSentWhileASignInIsPendingAsync(string place, string expectedEnd)
    {
        using var rig = new RenewalRig();
        IntegrationLogin pending = await rig.Storage.BeginIntegrationLoginAsync(rig.Owner);

        Assert.Equal(expectedEnd, await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Empty(rig.Handler.SentTokens);
        Assert.Equal("original", rig.StoredToken());
        Assert.True(rig.Storage.IsIntegrationLoginCurrent(pending));
    }

    [Theory]
    [InlineData("refresh", "canceled")]
    [InlineData("reconnect", "completed")]
    [InlineData("pictures", "completed")]
    public async Task ASignOutWhileTheLoginIsWaitedForEndsAndSoDoesTheRunAsync(string place, string expectedEnd)
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        // The sign-out asked for the login first, so it is over when the run gets its turn.
        Task signOut = rig.Service.LogoutAsync(rig.Owner);
        Task<string> run = rig.RunAsync(place);
        await Task.Delay(200);
        await container.DisposeAsync();

        await signOut.WaitAsync(RenewalRig.Limit);
        Assert.Equal(expectedEnd, await run.WaitAsync(RenewalRig.Limit));
        Assert.Empty(rig.Handler.SentTokens);
        Assert.Null(rig.StoredToken());
        Assert.False(rig.Service.IsAuthenticated);
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("pictures")]
    public async Task ARenewalDoesNotHoldTheLoginWhileASignInMapsItsGamesAsync(string place)
    {
        using var rig = new EpicSignInMappingTests.Rig();
        TaskCompletionSource mapping = NewSignal();
        rig.Handler.Before = async (request, cancellationToken) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/assets/Windows", StringComparison.Ordinal)) return;
            mapping.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        await rig.SignInAsync();
        await mapping.Task.WaitAsync(RenewalRig.Limit);
        ((EpicOAuthTokens)Field("_currentTokens").GetValue(rig.Service)!).ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        Task renewal = place == "reconnect"
            ? (Task)typeof(EpicMappingService).GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(rig.Service, [CancellationToken.None])!
            : rig.Service.RefreshImagesAsync();
        await Task.Delay(200);

        // The mapping still runs, and a request for the login gets it.
        Assert.True(rig.IsProcessingLogin);
        await using (IntegrationLease free = await rig.Fixture.Epic.AcquireIntegrationLoginAsync(rig.Fixture.Owner).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.NotNull(free);
        await rig.Service.LogoutAsync(rig.Fixture.Owner).WaitAsync(RenewalRig.Limit);

        await Record.ExceptionAsync(() => renewal.WaitAsync(RenewalRig.Limit));
        Assert.True(renewal.IsCompleted, "the renewal still waits for the sign-in's mapping");
        Assert.False(rig.Service.IsAuthenticated);
    }

    [Fact]
    public async Task ASignInWhoseAccountCopyCannotBeWrittenEndsSignedInAndTheNextRenewalUsesItAsync()
    {
        using var rig = new RenewalRig();
        EpicLoginUrlResponse start = await rig.Service.GetAuthorizationUrl(rig.Owner);
        rig.Storage.FailNextSave(accountCopy: true);

        await rig.Service.OnAuthCodeReceivedAsync("code", caller: rig.Owner, attemptId: start.AttemptId).WaitAsync(RenewalRig.Limit);

        EpicMappingAuthStatus status = rig.Service.GetAuthStatus(rig.Owner, start.AttemptId);
        Assert.True(status.IsAuthenticated);
        Assert.Equal(OperationStatus.Completed, status.LoginEnding?.Status);
        Assert.Equal("for-the-container", rig.StoredToken());
        Assert.NotEqual("original", rig.Storage.GetSavedLogin(rig.Owner.AccountId!.Value).RefreshToken);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => Field("_processingLogin").GetValue(rig.Service) is null);
        Assert.Equal("completed", await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit));
        Assert.Equal(["for-the-container"], rig.Handler.SentTokens);
    }

    [Fact]
    public async Task ALoginThatCouldNotBeCheckedSaysSoUntilARenewalWorksAsync()
    {
        using var rig = new RenewalRig();
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
        rig.Handler.OnRenewal = () => throw StubHttpMessageHandler.UnreachableException(
            timeout: false, "account-public-service-prod.ol.epicgames.com");

        Assert.Equal("failed", await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit));

        Assert.False(rig.Service.IsAuthenticated);
        Assert.True(rig.Service.GetAuthStatus().LoginUnchecked);
        Assert.True(rig.StatusEvents > 0, "no page was told to read the status again");

        rig.Handler.OnRenewal = null;
        Assert.Equal("completed", await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit));
        Assert.True(rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
    }

    [Theory]
    [InlineData("refusal")]
    [InlineData("sign-out")]
    [InlineData("sign-in")]
    public async Task ARefusalASignOutAndASignInEndTheUncheckedLoginAsync(string ending)
    {
        using var rig = new RenewalRig();
        rig.Handler.OnRenewal = () => throw StubHttpMessageHandler.UnreachableException(
            timeout: true, "account-public-service-prod.ol.epicgames.com");
        await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);
        Assert.True(rig.Service.GetAuthStatus().LoginUnchecked);

        if (ending == "refusal")
        {
            rig.Handler.OnRenewal = () => throw new ValidationException("refused");
            await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);
        }
        else if (ending == "sign-out") await rig.Service.LogoutAsync(rig.Owner).WaitAsync(RenewalRig.Limit);
        else
        {
            EpicLoginUrlResponse start = await rig.Service.GetAuthorizationUrl(rig.Owner);
            await rig.Service.OnAuthCodeReceivedAsync("code", caller: rig.Owner, attemptId: start.AttemptId).WaitAsync(RenewalRig.Limit);
        }

        Assert.Equal(ending == "sign-in", rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
    }

    [Fact]
    public async Task ARenewalDoesNotSendATokenWhenTheRenewalFileCannotBeWrittenAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var rig = new RenewalRig();
        string renewalPath = rig.Storage.GetCredentialsFilePath() + ".renewal";
        File.CreateSymbolicLink(renewalPath, "/dev/full");

        Assert.Equal("failed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));

        Assert.Empty(rig.Handler.SentTokens);
        Assert.True(rig.Service.IsAuthenticated);
        Assert.Null(new FileInfo(renewalPath).LinkTarget);
        Assert.False(File.Exists(renewalPath));
        Assert.Equal("original", rig.StoredToken());

        // Once the folder accepts writes again, the next renewal sends the preserved token and stores the new one.
        Assert.Equal("completed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));
        Assert.Equal(["original"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
        await rig.Service.LogoutAsync(rig.Owner).WaitAsync(RenewalRig.Limit);
        Assert.False(rig.Service.IsAuthenticated);
        Assert.Null(rig.StoredToken());
    }

    [Fact]
    public async Task ARenewalWritesAtLeast64KbOwnerOnlyAndMovesTheSameInodeAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var rig = new RenewalRig();
        string credentialsPath = rig.Storage.GetCredentialsFilePath();
        string renewalPath = credentialsPath + ".renewal";
        long reservedLength = 0;
        UnixFileMode reservedMode = UnixFileMode.None;
        string? reservedInode = null;
        rig.Handler.OnRenewal = () =>
        {
            if (OperatingSystem.IsLinux())
            {
                var reservedFile = new FileInfo(renewalPath);
                Assert.True(reservedFile.Exists);
                reservedLength = reservedFile.Length;
                reservedMode = File.GetUnixFileMode(renewalPath);
                reservedInode = FileInode(renewalPath);
            }
        };

        Assert.Equal("completed", await rig.RunAsync("container").WaitAsync(RenewalRig.Limit));

        Assert.True(reservedLength >= 64 * 1024, $"reserved file length was {reservedLength}");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, reservedMode);
        Assert.False(File.Exists(renewalPath));
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(reservedInode, FileInode(credentialsPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(credentialsPath));
    }

    [Theory]
    [InlineData("stored")]
    [InlineData("refused")]
    [InlineData("canceled-during-send")]
    [InlineData("canceled-before-send")]
    [InlineData("removed")]
    [InlineData("replaced")]
    public async Task ARenewalLeavesNoReservedFileOnAnyExitAsync(string exit)
    {
        using var rig = new RenewalRig();
        string renewalPath = rig.Storage.GetCredentialsFilePath() + ".renewal";
        using var cancel = new CancellationTokenSource();

        switch (exit)
        {
            case "refused":
                rig.Handler.OnRenewal = () => throw new ValidationException("refused");
                break;
            case "canceled-during-send":
                rig.Handler.OnRenewal = () => throw new OperationCanceledException("canceled before answer");
                break;
            case "canceled-before-send":
                await cancel.CancelAsync();
                break;
            case "removed":
                rig.Handler.OnRenewal = () => rig.Storage.ClearAuthData();
                break;
            case "replaced":
                rig.Handler.OnRenewal = () => rig.Storage.SaveAuthData(new EpicAuthData
                {
                    OwnerAccountId = rig.Owner.AccountId,
                    RefreshToken = "other",
                    AccountId = "acct-B"
                });
                break;
        }

        string outcome;
        try
        {
            outcome = await rig.RunAsync("container", cancel.Token).WaitAsync(RenewalRig.Limit);
        }
        catch (ValidationException) when (exit == "refused")
        {
            outcome = "refused";
        }

        Assert.Equal(exit switch
        {
            "stored" => "completed",
            "refused" => "refused",
            _ => "canceled"
        }, outcome);
        Assert.False(File.Exists(renewalPath));
        Assert.Null(new FileInfo(renewalPath).LinkTarget);
    }

    [Fact]
    public async Task AGameCountSavedDuringARenewalLeavesTheReservedFileIntactAsync()
    {
        using var rig = new RenewalRig();
        string renewalPath = rig.Storage.GetCredentialsFilePath() + ".renewal";
        long lengthAfterCountSave = 0;
        rig.Handler.OnRenewal = () =>
        {
            rig.Storage.UpdateAuthData(auth => auth.GamesDiscovered = 7, saveSavedLogin: false);
            lengthAfterCountSave = new FileInfo(renewalPath).Length;
        };

        Assert.Equal("completed", await rig.RunAsync("container").WaitAsync(RenewalRig.Limit));

        Assert.True(lengthAfterCountSave >= 64 * 1024, $"reserved file length after count save was {lengthAfterCountSave}");
        Assert.False(File.Exists(renewalPath));
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(7, rig.Storage.GetAuthData().GamesDiscovered);
    }

    [Fact]
    public async Task ARenewalRecreatesAMissingLoginFolderAndStoresTheNewLoginAsync()
    {
        using var rig = new RenewalRig();
        string authDirectory = rig.Storage.GetAuthDirectory();
        string renewalPath = rig.Storage.GetCredentialsFilePath() + ".renewal";
        Directory.Delete(authDirectory, recursive: true);

        Assert.Equal("completed", await rig.RunAsync("container").WaitAsync(RenewalRig.Limit));

        Assert.Equal(["original"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.False(File.Exists(renewalPath));
    }

    private static string FileInode(string path)
    {
        var statProcess = new ProcessStartInfo("stat") { RedirectStandardOutput = true, UseShellExecute = false };
        statProcess.ArgumentList.Add("-c");
        statProcess.ArgumentList.Add("%i");
        statProcess.ArgumentList.Add(path);
        using Process process = Process.Start(statProcess)!;
        string output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private const string WaitingStage = "common.notifications.operationWaiting";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static FieldInfo Field(string name) =>
        typeof(EpicMappingService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    /// A signed-in Epic whose access token has run out, so each of its four places that need a token renews the saved login.
    /// </summary>
    internal sealed class RenewalRig : IDisposable
    {
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        private readonly string _root = Path.Combine(Path.GetTempPath(), "epic-renewal", Guid.NewGuid().ToString("N"));
        private readonly AuthCredentialFormatTests.TempDirPathResolver _paths;
        private readonly SecureStateEncryptionService _encryption;
        private readonly HttpClient _http;
        private readonly ServiceProvider _services;
        private readonly RecordingNotificationProxy _sent;

        public RenewalRig(TimeSpan? httpTimeout = null)
        {
            Directory.CreateDirectory(_root);
            _paths = new AuthCredentialFormatTests.TempDirPathResolver(_root);
            var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), _paths);
            _encryption = new SecureStateEncryptionService(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "keys"))), keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            Storage = new FailingEpicStorage(_paths, _encryption);
            Storage.SaveAuthData(new EpicAuthData
            {
                OwnerAccountId = Owner.AccountId,
                RefreshToken = "original",
                DisplayName = "owner",
                AccountId = "acct-A"
            });
            _http = new HttpClient(Handler) { Timeout = httpTimeout ?? TimeSpan.FromMinutes(5) };
            _services = new ServiceCollection()
                .AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(Tracker, NullLogger<OperationConflictChecker>.Instance))
                .AddSingleton<IHostApplicationLifetime>(Lifetime)
                .BuildServiceProvider();
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            _sent = (RecordingNotificationProxy)(object)notifications;
            Service = new OneRunEpicService(
                new EpicApiDirectClient(_http, NullLogger<EpicApiDirectClient>.Instance),
                Storage,
                notifications,
                new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
                    .UseInMemoryDatabase($"epic_renewal_{Guid.NewGuid():N}").Options),
                Tracker,
                _services.GetRequiredService<IServiceScopeFactory>());
            Field("_isAuthenticated").SetValue(Service, true);
            Field("_isRunning").SetValue(Service, 1);
            ((TaskCompletionSource<bool>)Field("_startupAutoReconnectCompleted").GetValue(Service)!).TrySetResult(true);
            Field("_currentTokens").SetValue(Service, new EpicOAuthTokens
            {
                AccessToken = "run-out",
                RefreshToken = "original",
                AccountId = "acct-A",
                DisplayName = "owner",
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            });
        }

        public IntegrationCaller Owner { get; } = new(Guid.NewGuid(), Guid.NewGuid(), true);
        public FailingEpicStorage Storage { get; }
        public RenewalHandler Handler { get; } = new();
        public OperationRepairTests.HostLifetime Lifetime { get; } = new();
        public EpicMappingService Service { get; }
        public UnifiedOperationTracker Tracker { get; } = new(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);

        public EpicOAuthTokens? CurrentTokens => (EpicOAuthTokens?)Field("_currentTokens").GetValue(Service);
        public int StatusEvents => _sent.Invocations.ToArray().Count(call => (string?)call.Args[0] == SignalREvents.EpicAuthStatusChanged);
        public List<ScheduledRunProgressEvent> Progress =>
            _sent.Invocations.ToArray().Where(call => call.Args.Length > 1).Select(call => call.Args[1]).OfType<ScheduledRunProgressEvent>().ToList();
        public List<string> Stages => Progress.Select(sent => sent.StageKey).ToList();
        public List<ScheduledRunCompleteEvent> Endings =>
            _sent.Invocations.ToArray().Where(call => call.Args.Length > 1).Select(call => call.Args[1]).OfType<ScheduledRunCompleteEvent>().ToList();

        /// <summary>The token a new process reads from the login file.</summary>
        public string? StoredToken() => new EpicAuthStorageService(
            NullLogger<EpicAuthStorageService>.Instance, _paths, _encryption).GetAuthData().RefreshToken;

        /// <summary>Runs one of the four places and says how it ended.</summary>
        public async Task<string> RunAsync(string place, CancellationToken cancellationToken = default)
        {
            try
            {
                switch (place)
                {
                    case "refresh":
                        Assert.True(Service.TryStartRefresh(cancellationToken: cancellationToken));
                        return await RefreshEndsAsync();
                    case "container":
                        await Service.CreatePrefillRefreshTokenAsync(Owner.AccountId, cancellationToken: cancellationToken);
                        return "completed";
                    case "reconnect":
                        Field("_isAuthenticated").SetValue(Service, false);
                        Field("_currentTokens").SetValue(Service, null);
                        RunWarning? failure = await (Task<RunWarning?>)typeof(EpicMappingService)
                            .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(Service, [cancellationToken])!;
                        return failure is null ? "completed" : "failed";
                    default:
                        await Service.RefreshImagesAsync(cancellationToken: cancellationToken);
                        return "completed";
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ServiceUnavailableException or ConflictException)
            {
                return ex is OperationCanceledException ? "canceled" : "failed";
            }
        }

        public async Task<string> RefreshEndsAsync()
        {
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => Field("_currentRefreshTask").GetValue(Service) is not null);
            await EpicRefusedRequestTests.RefreshTask(Service);
            return EpicRefusedRequestTests.LastRun(Tracker).Status;
        }

        public async Task AssertLoginIsFreeAsync()
        {
            await using IntegrationLease free = await Storage.BeginIntegrationReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        public void Dispose()
        {
            Handler.Hold?.TrySetResult();
            Service.Dispose();
            _http.Dispose();
            _services.Dispose();
            Directory.Delete(_root, true);
        }
    }

    /// <summary>The schedule loop runs one refresh at once, so a stop meets it the way the host's stop does.</summary>
    private sealed class OneRunEpicService(
        EpicApiDirectClient client, EpicAuthStorageService storage, ISignalRNotificationService notifications,
        IDbContextFactory<AppDbContext> contexts, IUnifiedOperationTracker tracker, IServiceScopeFactory scopes)
        : EpicMappingService(NullLogger<EpicMappingService>.Instance, client, storage, notifications, contexts, tracker, scopes,
            DispatchProxy.Create<IStateService, NullReturningProxy>())
    {
        protected override Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => ExecuteWorkAsync(stoppingToken);
    }

    internal sealed class FailingEpicStorage(IPathResolver paths, SecureStateEncryptionService encryption)
        : EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption)
    {
        private bool? _failNext;
        private readonly SaveBesideRead _besideRead = new();

        /// <summary>The next write of the main login file, or of the account's own copy, fails once.</summary>
        public void FailNextSave(bool accountCopy) => _failNext = accountCopy;

        public Task SavedBesideRead => _besideRead.Saved;

        /// <summary>Another caller saves the login right after the next <see cref="GetIntegrationSnapshot"/> read it.</summary>
        public void SaveBesideNextRead(Action<EpicAuthData> updater) => _besideRead.OnNextRead(() =>
        {
            UpdateAuthData(updater);
            return Task.CompletedTask;
        });

        public override (long Version, EpicAuthData Auth) GetIntegrationSnapshot()
        {
            (long Version, EpicAuthData Auth) snapshot = base.GetIntegrationSnapshot();
            _besideRead.AfterRead(SyncRoot, snapshot.Version, () => IntegrationVersion);
            return snapshot;
        }

        protected override PersistedEpicAuthData SaveFile(string path, EpicAuthData login, bool savedLogin = false)
        {
            if (_failNext != savedLogin) return base.SaveFile(path, login, savedLogin);
            _failNext = null;
            throw new IOException("Injected write failure");
        }
    }

    /// <summary>Answers each renewal with a new token, a prefill's token exchange, and a library of one game.</summary>
    internal sealed class RenewalHandler : HttpMessageHandler
    {
        public List<string> SentTokens { get; } = [];
        public TaskCompletionSource Reached { get; } = NewSignal();

        /// <summary>A renewal waits for this before it is answered, as long as its connection is not given up.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public Action? OnRenewal { get; set; }

        public Func<Task>? OnLibrary { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/exchange", StringComparison.Ordinal)) return StubHttpMessageHandler.JsonResponse("""{"code":"exchange"}""");
            if (path.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (!body.Contains("grant_type=refresh_token", StringComparison.Ordinal)) return Token("for-the-container");
                SentTokens.Add(StubHttpMessageHandler.SentRefreshToken(body));
                int renewal = SentTokens.Count;
                OnRenewal?.Invoke();
                Reached.TrySetResult();
                // TaskCompletionSource.Task takes no token
                if (Hold is not null) await Hold.Task.WaitAsync(cancellationToken);
                return Token($"renewed-{renewal}");
            }
            if (path.EndsWith("/assets/Windows", StringComparison.Ordinal))
            {
                if (OnLibrary is not null) await OnLibrary();
                return StubHttpMessageHandler.JsonResponse(OneAsset);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        internal static HttpResponseMessage Token(string refreshToken) => StubHttpMessageHandler.JsonResponse(
            $$"""{"access_token":"access","refresh_token":"{{refreshToken}}","expires_at":"{{DateTime.UtcNow.AddHours(1):O}}","expires_in":3600,"refresh_expires":3600,"account_id":"acct-A","displayName":"owner"}""");
    }

    private sealed class Rig : IDisposable
    {
        private readonly HttpClient _http;
        private readonly Action<HttpRequestMessage>? _onRequest;
        private readonly Func<Task>? _onFirstDbContext;
        private int _dbContextCalls;

        public Rig(string assetsJson, bool tokenExpired, Action<HttpRequestMessage>? onRequest = null, Func<Task>? onFirstDbContext = null, HttpStatusCode tokenStatus = HttpStatusCode.OK)
        {
            _onRequest = onRequest;
            _onFirstDbContext = onFirstDbContext;
            Root = Path.Combine(Path.GetTempPath(), "epic-token-write", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(Root);
            var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            var encryption = new SecureStateEncryptionService(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(Root, "keys"))), keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            Storage = new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            Storage.SaveAuthData(new EpicAuthData { RefreshToken = "refresh", DisplayName = "owner", AccountId = "acct-A" });

            _http = new HttpClient(new RouteHandler(assetsJson, request => _onRequest?.Invoke(request), tokenStatus));
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"epic_token_write_{Guid.NewGuid():N}")
                .Options;
            Tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            var state = DispatchProxy.Create<IStateService, RecordingState>();
            State = (RecordingState)(object)state;
            Services = new ServiceCollection()
                .AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(Tracker, NullLogger<OperationConflictChecker>.Instance))
                .AddSingleton<IHostApplicationLifetime>(new OperationRepairTests.HostLifetime())
                .BuildServiceProvider();
            Service = new EpicMappingService(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(_http, NullLogger<EpicApiDirectClient>.Instance),
                Storage,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new CallbackDbContexts(options, () =>
                {
                    if (Interlocked.Increment(ref _dbContextCalls) == 1 && _onFirstDbContext is not null)
                    {
                        _onFirstDbContext().GetAwaiter().GetResult();
                    }
                }),
                Tracker,
                Services.GetRequiredService<IServiceScopeFactory>(),
                state);
            StateTestMethods.SignIn(Service);
            SetCurrentTokens(new EpicOAuthTokens
            {
                AccessToken = "access",
                RefreshToken = "refresh",
                AccountId = "acct-A",
                DisplayName = "owner",
                ExpiresAt = tokenExpired ? DateTime.UtcNow.AddMinutes(-1) : DateTime.UtcNow.AddHours(1)
            });
        }

        public string Root { get; }
        public EpicAuthStorageService Storage { get; }
        public EpicMappingService Service { get; }
        public UnifiedOperationTracker Tracker { get; }
        public RecordingState State { get; }
        private ServiceProvider Services { get; }

        public void SetCurrentTokens(EpicOAuthTokens tokens) =>
            typeof(EpicMappingService)
                .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Service, tokens);

        public EpicOAuthTokens? GetCurrentTokens() =>
            (EpicOAuthTokens?)typeof(EpicMappingService)
                .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Service);

        public async Task<OperationRun> RunScheduledRefreshAsync()
        {
            Assert.True(Service.TryStartRefresh());
            await (Task)typeof(EpicMappingService)
                .GetField("_currentRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Service)!;
            return Assert.Single(Tracker.GetRuns().Runs);
        }

        // A scheduled run that starts while the service holds the saved login but is signed out, the state a failed
        // renewal at startup leaves.
        public async Task<OperationRun> RunSignedOutScheduleAsync()
        {
            typeof(EpicMappingService)
                .GetField("_isAuthenticated", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Service, false);
            typeof(EpicMappingService)
                .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Service, null);
            typeof(EpicMappingService)
                .GetField("_isRunning", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Service, 1);
            ((TaskCompletionSource<bool>)typeof(EpicMappingService)
                .GetField("_startupAutoReconnectCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Service)!).TrySetResult(true);
            await (Task)typeof(EpicMappingService)
                .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Service, [CancellationToken.None])!;
            return Assert.Single(Tracker.GetRuns().Runs);
        }

        public void Dispose()
        {
            Service.Dispose();
            _http.Dispose();
            Services.Dispose();
            Directory.Delete(Root, true);
        }
    }

    // Answers the library request with the given assets and the token request with a rotated token for account A;
    // every other request is a 404, which the mapping treats as "no data".
    private sealed class RouteHandler(string assetsJson, Action<HttpRequestMessage> onRequest, HttpStatusCode tokenStatus) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest(request);
            var url = request.RequestUri!.ToString();
            if (url.Contains("/assets/Windows?label=Live", StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(assetsJson));
            }
            if (url.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return Task.FromResult(tokenStatus == HttpStatusCode.OK
                    ? RenewalHandler.Token("rotated")
                    : new HttpResponseMessage(tokenStatus) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class CallbackDbContexts(DbContextOptions<AppDbContext> options, Action onCreate)
        : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            onCreate();
            return new AppDbContext(options);
        }

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private class RecordingState : NullReturningProxy
    {
        public int LastCollectionWrites { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IStateService.SetEpicMappingLastCollection) && args![0] is not null)
            {
                LastCollectionWrites++;
            }
            return base.Invoke(targetMethod, args);
        }
    }
}
