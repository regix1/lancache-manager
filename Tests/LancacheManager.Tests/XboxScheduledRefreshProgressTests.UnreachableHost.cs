using System.Net;
using System.Reflection;
using System.Text;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    private const string HostUnreachableKey = "errors.http.hostUnreachable";
    private const string UserAuthTokenBody = """{"Token":"xbl-token"}""";
    private const string XstsTokenBody = """{"Token":"xsts-token","DisplayClaims":{"xui":[{"uhs":"uhs","xid":"xuid"}]}}""";
    private const string ProfileBody = """{"profileUsers":[{"settings":[{"id":"Gamertag","value":"Test Gamer"}]}]}""";
    private const string EmptyTitlesBody = """{"titles":[]}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XboxSignInStart_WhenHostUnreachable_NamesTheHostAsync(bool timeout)
    {
        using var auth = new StubHttpMessageHandler((_, _) => throw StubHttpMessageHandler.UnreachableException(timeout, "login.live.com"));
        using var harness = new Harness(authHandler: auth);

        ServiceUnavailableException ex = await Assert.ThrowsAsync<ServiceUnavailableException>(
            () => harness.Service.StartLoginAsync());

        Assert.Equal(HostUnreachableKey, ex.StageKey);
        Assert.Equal("login.live.com", ex.Context?["host"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XboxSignInAfterCode_WhenHostUnreachable_NamesTheHostInEndingAsync(bool timeout)
    {
        using var auth = new StubHttpMessageHandler((request, _) =>
        {
            string url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.DeviceCodeUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"user_code":"ABCD-EFGH","device_code":"DEV","verification_uri":"https://microsoft.com/link","interval":1,"expires_in":900}"""));
            }
            if (url == XboxAuthConstants.TokenUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ApprovedTokenBody));
            }
            if (url == XboxAuthConstants.UserAuthUrl)
            {
                throw StubHttpMessageHandler.UnreachableException(timeout, "user.auth.xboxlive.com");
            }
            throw new InvalidOperationException($"Unexpected URL: {url}");
        });
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var attempt = Guid.NewGuid();

        await harness.Service.StartLoginAsync(null, caller: owner, attemptId: attempt);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        SignalRNotifications.XboxMappingAuthStateChanged authState =
            Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
                harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        Assert.Equal(OperationStatus.Failed, authState.Status);
        Assert.Equal(HostUnreachableKey, authState.StageKey);
        Assert.Null(authState.Error);
        Assert.Null(authState.Message);
        Assert.NotNull(authState.Context);
        Assert.Equal("user.auth.xboxlive.com", authState.Context["host"]);
        Assert.Null(authState.Context["errorDetail"]);

        IntegrationLoginEnding? ending = harness.Service.GetAuthStatus(owner, attempt).LoginEnding;
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal(HostUnreachableKey, ending.StageKey);
        Assert.Equal("user.auth.xboxlive.com", ending.Context?["host"]);
        Assert.Null(ending.Context?["errorDetail"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XboxSignInAfterSave_WhenTitleHostUnreachable_EndsCardFailedAndKeepsLoginAsync(bool timeout)
    {
        using var auth = new StubHttpMessageHandler((request, _) =>
        {
            string url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.DeviceCodeUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"user_code":"ABCD-EFGH","device_code":"DEV","verification_uri":"https://microsoft.com/link","interval":1,"expires_in":900}"""));
            }
            if (url == XboxAuthConstants.TokenUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ApprovedTokenBody));
            }
            if (url is XboxAuthConstants.UserAuthUrl or XboxAuthConstants.DeviceAuthUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(UserAuthTokenBody));
            }
            if (url == XboxAuthConstants.XstsAuthUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(XstsTokenBody));
            }
            if (url.StartsWith(XboxAuthConstants.ProfileBaseUrl, StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ProfileBody));
            }
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal))
            {
                throw StubHttpMessageHandler.UnreachableException(timeout, "titlehub.xboxlive.com");
            }
            throw new InvalidOperationException($"Unexpected URL: {url}");
        });
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(null, caller: owner);
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.False(terminal.Success);
        Assert.Equal(HostUnreachableKey, terminal.StageKey);

        OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
        Assert.Equal(HostUnreachableKey, run.FailureReason?.StageKey);
        Assert.Equal("titlehub.xboxlive.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(harness.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.True(harness.Service.IsAuthenticated);
        Assert.Equal("replacement", harness.AuthStorage.GetAuthData().RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XboxCatalogRefresh_WhenLibraryHostUnreachable_RunsLaterStepsEndsFailedAndSkipsOneMinuteRetryAsync(bool timeout)
    {
        var bannerRequests = 0;
        using var auth = new StubHttpMessageHandler((request, _) =>
        {
            string url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.TokenUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ApprovedTokenBody));
            }
            if (url is XboxAuthConstants.UserAuthUrl or XboxAuthConstants.DeviceAuthUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(UserAuthTokenBody));
            }
            if (url == XboxAuthConstants.XstsAuthUrl)
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(XstsTokenBody));
            }
            if (url.StartsWith(XboxAuthConstants.ProfileBaseUrl, StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ProfileBody));
            }
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal))
            {
                throw StubHttpMessageHandler.UnreachableException(timeout, "titlehub.xboxlive.com");
            }
            throw new InvalidOperationException($"Unexpected URL: {url}");
        });
        using var catalog = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref bannerRequests);
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(CatalogWithoutBanners));
        });
        using var harness = new Harness(catalog, auth);
        await using (AppDbContext db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping
            {
                ProductId = "9NBLGGH4R315",
                Title = "Test Title",
                ImageUrl = null
            });
            await db.SaveChangesAsync();
        }
        SaveXboxLogin(harness);
        StateTestMethods.SignIn(harness.Service);

        Func<CancellationToken, Task> work = typeof(XboxCatalogMappingService)
            .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<CancellationToken, Task>>(harness.Service);
        MethodInfo runScheduledWork = typeof(ScheduledServiceBase)
            .GetMethod("RunScheduledWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var scheduleGate = ScheduledServiceBase.ScheduleRunGate;
        ScheduledServiceBase.ScheduleRunGate = null;
        using var stopping = new CancellationTokenSource();
        try
        {
            var startedUtc = DateTime.UtcNow;
            var tick = (Task)runScheduledWork.Invoke(harness.Service,
                [harness.Service.ScheduleServiceKey, RunTrigger.Scheduled, work, "{ServiceName} run failed", (Action)(() => { }), null, true, stopping.Token])!;
            await tick.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(harness.Service.NextRunUtc is null || harness.Service.NextRunUtc.Value > startedUtc.AddMinutes(5),
                $"expected no 1-minute retry delay, got NextRunUtc={harness.Service.NextRunUtc:O}");
        }
        finally
        {
            ScheduledServiceBase.ScheduleRunGate = scheduleGate;
        }

        List<ProgressSnapshot> events = harness.Notifications.XboxLifecycleEvents();
        Assert.Contains(events, e => e.StageKey == "signalr.xboxMapping.resolving");
        Assert.Contains(events, e => e.StageKey == "signalr.xboxMapping.backfilling");
        Assert.True(Volatile.Read(ref bannerRequests) > 0, "the banner step never ran after the library host failed");

        ProgressSnapshot terminal = Assert.Single(events, e => e.IsTerminal);
        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.False(terminal.Success);
        Assert.Equal(HostUnreachableKey, terminal.StageKey);

        OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
        Assert.Equal("failed", run.Status);
        Assert.Equal(HostUnreachableKey, run.Error);
        Assert.Equal(HostUnreachableKey, run.FailureReason?.StageKey);
        Assert.Equal("titlehub.xboxlive.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(harness.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.DoesNotContain(run.Warnings, warning => warning.StageKey == "common.notifications.warnings.xboxStepsFailed");
        Assert.False(string.IsNullOrEmpty(harness.AuthStorage.GetAuthData().RefreshToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XboxCatalogRefresh_WithSavedLoginAndNoSession_WhenHostUnreachable_NamesHostAndKeepsLoginAsync(bool timeout)
    {
        using var auth = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.ToString() == XboxAuthConstants.TokenUrl)
            {
                throw StubHttpMessageHandler.UnreachableException(timeout, "login.live.com");
            }
            throw new InvalidOperationException($"Unexpected URL: {request.RequestUri}");
        });
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SaveXboxLogin(harness);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Failed, terminal.Status);
        Assert.False(terminal.Success);
        Assert.Equal(HostUnreachableKey, terminal.StageKey);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);

        OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
        Assert.Equal(HostUnreachableKey, run.FailureReason?.StageKey);
        Assert.Equal("login.live.com", run.FailureReason?.Context["host"]);
        Assert.Null(run.FailureReason?.Context["errorDetail"]);
        Assert.Null(harness.Tracker.GetOperation(run.OperationId)?.ErrorDetail);
        Assert.Equal("original", harness.AuthStorage.GetAuthData().RefreshToken);
    }

    [Fact]
    public async Task XboxCatalogRefresh_WithNoSavedLogin_ReportsSkippedNotSignedInAsync()
    {
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Skipped, terminal.Status);
        Assert.Equal("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
    }

    [Fact]
    public async Task XboxCatalogRefresh_WithSavedLoginAndNoSession_WhenLibraryHasNothingNew_EndsCompletedAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true
        };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SaveXboxLogin(harness);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.True(terminal.Success);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
        Assert.True(harness.Service.IsAuthenticated);
    }

    [Fact]
    public async Task XboxCatalogRefresh_WithSavedLoginAndNoSession_WhenLoginRefused_EndsFailedNamingTheRefusalAsync()
    {
        using var auth = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.ToString() == XboxAuthConstants.TokenUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json")
                });
            }
            throw new InvalidOperationException($"Unexpected URL: {request.RequestUri}");
        });
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SaveXboxLogin(harness);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Failed, terminal.Status);
        OperationRun run = Assert.Single(harness.Tracker.GetRuns().Runs);
        Assert.Equal("errors.integration.reauthenticationRequired", run.FailureReason?.StageKey);
        Assert.False(harness.Service.IsAuthenticated);
        Assert.True(string.IsNullOrEmpty(harness.AuthStorage.GetAuthData().RefreshToken));
    }

    [Fact]
    public async Task XboxFirstRefresh_WaitsForStartupReconnect_BeforeReadingLibraryAsync()
    {
        var tokenReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCalls = 0;
        var titleHubCalls = 0;
        using var auth = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            string url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.TokenUrl)
            {
                if (Interlocked.Increment(ref tokenCalls) == 1)
                {
                    tokenReached.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    await tokenRelease.Task.WaitAsync(cancellationToken);
                }
                return StubHttpMessageHandler.JsonResponse(ApprovedTokenBody);
            }
            if (url is XboxAuthConstants.UserAuthUrl or XboxAuthConstants.DeviceAuthUrl)
            {
                return StubHttpMessageHandler.JsonResponse(UserAuthTokenBody);
            }
            if (url == XboxAuthConstants.XstsAuthUrl)
            {
                return StubHttpMessageHandler.JsonResponse(XstsTokenBody);
            }
            if (url.StartsWith(XboxAuthConstants.ProfileBaseUrl, StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(ProfileBody);
            }
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref titleHubCalls);
                return StubHttpMessageHandler.JsonResponse(EmptyTitlesBody);
            }
            throw new InvalidOperationException($"Unexpected URL: {url}");
        });
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SaveXboxLogin(harness);
        using var cts = new CancellationTokenSource();

        try
        {
            var initialize = (Task)typeof(XboxCatalogMappingService)
                .GetMethod("InitializeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(harness.Service, [cts.Token])!;
            await initialize;
            await tokenReached.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Task<XboxCatalogRefreshResult> refresh = harness.Service.RefreshNowAsync(cancellationToken: cts.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(500), cts.Token);

            Assert.False(refresh.IsCompleted, "the first refresh did not wait for the startup reconnect");
            Assert.Equal(1, Volatile.Read(ref tokenCalls));

            tokenRelease.TrySetResult();
            await refresh.WaitAsync(TimeSpan.FromSeconds(20));
            await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            tokenRelease.TrySetResult();
        }

        Assert.Equal(1, Volatile.Read(ref titleHubCalls));
        Assert.True(harness.Service.IsAuthenticated);
        ProgressSnapshot terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
    }

    private static void SaveXboxLogin(Harness harness)
    {
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        harness.AuthStorage.SaveAuthData(new XboxAuthData
        {
            OwnerAccountId = Guid.NewGuid(),
            RefreshToken = "original",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64()
        });
    }
}
