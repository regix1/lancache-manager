using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A catalog refresh whose follow-up step failed still saved its games, so it ends completed with a
/// warning naming how many steps failed rather than a clean green run.
/// </summary>
public sealed class EpicCatalogRefreshWarningTests
{
    [Fact]
    public async Task AnEpicRefreshWhoseCdnStepFailedEndsAmberAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "epic-refresh-warning", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            var encryption = new SecureStateEncryptionService(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))), keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            var storage = new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            storage.SaveAuthData(new EpicAuthData { RefreshToken = "refresh", DisplayName = "owner" });

            using var http = new HttpClient(new CdnStepFailsHandler());
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"epic_refresh_warning_{Guid.NewGuid():N}")
                .Options;
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using var services = new ServiceCollection().AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance)).BuildServiceProvider();
            using var service = new EpicMappingService(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
                storage,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new TestDbContextFactory(options),
                tracker,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>());
            typeof(EpicMappingService)
                .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, new EpicOAuthTokens
                {
                    AccessToken = "access",
                    RefreshToken = "refresh",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                });

            using var source = new CancellationTokenSource();
            await using var reporter = new MappingOperationReporter(
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                tracker,
                MappingOperations.Epic,
                new RunNotice(NotificationMode.Manual, RunTrigger.Manual),
                NullLogger.Instance,
                cancellationToken: source.Token);
            await reporter.StartAsync();

            await (Task)typeof(EpicMappingService)
                .GetMethod("RefreshCatalogAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(service, [reporter, reporter.Token])!;

            var warning = Assert.Single(tracker.GetOperation(reporter.OperationId)!.Warnings);
            Assert.Equal("common.notifications.warnings.epicStepsFailed", warning.StageKey);
            Assert.Equal(1, warning.Context["count"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AnEpicStepThatTimesOutEndsAmberAndTheRefreshGoesOnAsync()
    {
        var handler = new TimingOutHandler(timeOutOnCall: 2);

        var run = await RunScheduledRefreshAsync(handler);

        Assert.Equal("completed", run.Status);
        var warning = Assert.Single(run.Warnings);
        Assert.Equal("common.notifications.warnings.epicStepsFailed", warning.StageKey);
        Assert.Equal(1, warning.Context["count"]);
        Assert.True(handler.Calls > 2, "the steps after the timed-out one never ran");
    }

    [Fact]
    public async Task AnEpicCatalogRequestThatTimesOutEndsRedAsync()
    {
        var run = await RunScheduledRefreshAsync(new TimingOutHandler(timeOutOnCall: 1));

        Assert.Equal("failed", run.Status);
    }

    private static async Task<OperationRun> RunScheduledRefreshAsync(HttpMessageHandler handler)
    {
        var root = Path.Combine(Path.GetTempPath(), "epic-refresh-timeout", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
            var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            var encryption = new SecureStateEncryptionService(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))), keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            var storage = new EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            storage.SaveAuthData(new EpicAuthData { RefreshToken = "refresh", DisplayName = "owner" });

            using var http = new HttpClient(handler);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"epic_refresh_timeout_{Guid.NewGuid():N}")
                .Options;
            var tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using var services = new ServiceCollection().AddSingleton<IOperationConflictChecker>(OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance)).BuildServiceProvider();
            using var service = new EpicMappingService(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
                storage,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new TestDbContextFactory(options),
                tracker,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>());
            StateTestMethods.SignIn(service);
            typeof(EpicMappingService)
                .GetField("_currentTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, new EpicOAuthTokens
                {
                    AccessToken = "access",
                    RefreshToken = "refresh",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                });

            Assert.True(service.TryStartRefresh());
            await (Task)typeof(EpicMappingService)
                .GetField("_currentRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)!;

            return Assert.Single(tracker.GetRuns().Runs);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AnEpicRefreshWhoseFreeGamesReadFailedEndsAmberAsync()
    {
        var run = await RunScheduledRefreshAsync(new FreeGamesUnavailableHandler());

        Assert.Equal("completed", run.Status);
        var warning = Assert.Single(run.Warnings);
        Assert.Equal("common.notifications.warnings.epicStepsFailed", warning.StageKey);
        Assert.Equal(1, warning.Context["count"]);
    }

    // An answer without the list of free games is a failed read; an empty list is an answer.
    [Theory]
    [InlineData("null", 1)]
    [InlineData("{}", 1)]
    [InlineData("""{"data":{"Catalog":{"searchStore":{}}}}""", 1)]
    [InlineData(NoFreeGames, 0)]
    public async Task AnEpicRefreshWarnsWhenTheFreeGamesListIsMissingAsync(string freeGames, int expectedFailedSteps)
    {
        OperationRun run = await RunScheduledRefreshAsync(new StubHttpMessageHandler((request, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(
                request.RequestUri!.ToString().Contains(FreeGamesUrlPart, StringComparison.Ordinal) ? freeGames : "[]"))));

        Assert.Equal("completed", run.Status);
        string[] expected = expectedFailedSteps == 0 ? [] : [$"common.notifications.warnings.epicStepsFailed {expectedFailedSteps}"];
        Assert.Equal(expected, run.Warnings.Select(warning => $"{warning.StageKey} {warning.Context["count"]}"));
    }

    // The library was read before with one game. An answer without the list fails the next refresh and keeps the number
    // of games and the login; an empty list ends the refresh as completed.
    [Theory]
    [InlineData("null", "failed")]
    [InlineData("[]", "completed")]
    public async Task AnEpicRefreshWithoutTheListOfGamesFailsAndKeepsTheCountAndTheLoginAsync(string assets, string expectedStatus)
    {
        using var rig = new EpicSignInMappingTests.Rig();
        await rig.SignInAsync();
        await rig.MappingEndsAsync();
        EpicAuthData before = rig.Fixture.Epic.GetAuthData();
        Assert.Equal(1, before.GamesDiscovered);
        rig.Handler.Assets = assets;

        Assert.True(rig.Service.TryStartRefresh());
        await ((Task)typeof(EpicMappingService)
            .GetField("_currentRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Service)!).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(expectedStatus, rig.Tracker.GetRuns().Runs.OrderBy(run => run.StartedAt).Last().Status);
        EpicAuthData after = rig.Fixture.Epic.GetAuthData();
        Assert.Equal(1, after.GamesDiscovered);
        Assert.Equal(before.RefreshToken, after.RefreshToken);
    }

    // The container is asked in the background after a sign-in, without a card, so the number stands in the log.
    [Theory]
    [InlineData("""{"apps":[],"failedApps":2}""", true)]
    [InlineData("""{"apps":[{"appId":"A","name":"Game A","cdnHost":"epicgames-download1.akamaized.net","chunkBaseUrl":"/Builds/Org/o-x/hash/default"}],"failedApps":2}""", true)]
    [InlineData("""{"apps":[],"failedApps":0}""", false)]
    [InlineData("""{"apps":[]}""", false)]
    public async Task TheGamesAnEpicContainerCouldNotReadAreLoggedWithTheirNumberAsync(string answer, bool warns)
    {
        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(command =>
            new DaemonClientConnectionLifecycleTests.Reply(true, Result: JsonSerializer.Deserialize<JsonElement>(
                command == "get-cdn-info" ? answer : """[{"appId":"A","name":"Game A"}]""")));
        using var rig = new EpicSignInMappingTests.Rig();
        var log = new CapturingLogger<EpicPrefillDaemonService>();
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"epic_container_catalog_{Guid.NewGuid():N}").Options);
        using var service = new EpicPrefillDaemonService(
            log,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance),
            new PrefillCacheService(database, NullLogger<PrefillCacheService>.Instance),
            rig.Service,
            new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
            new TestLancacheServerLocator(),
            new UnavailableContainerGatewayFactory());
        var sessions = (System.Collections.Concurrent.ConcurrentDictionary<string, DaemonSession>)typeof(PrefillDaemonServiceBase)
            .GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        sessions["epic-catalog"] = new DaemonSession
        {
            Id = "epic-catalog",
            UserId = Guid.NewGuid(),
            Status = DaemonSessionStatus.Active,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Client = daemon.Client
        };

        await ((Task)typeof(EpicPrefillDaemonService)
            .GetMethod("CollectSessionGameMappingsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [])!).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("get-cdn-info", daemon.Commands);
        string[] expected = warns ? ["Epic session epic-catalog could not read 2 game(s) of its catalog"] : [];
        Assert.Equal(expected, log.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message));
    }

    private const string FreeGamesUrlPart = "freeGamesPromotions";

    // A promotions answer with no games in it, which the free-games step reads as nothing to add.
    internal const string NoFreeGames = """{"data":{"Catalog":{"searchStore":{"elements":[]}}}}""";

    /// <summary>
    /// Answers the owned-assets request with no assets, then fails the next request the way a dropped
    /// connection does, which is the CDN step's own assets request.
    /// </summary>
    private sealed class CdnStepFailsHandler : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                throw new HttpRequestException("connection dropped");
            }

            var body = request.RequestUri!.ToString().Contains(FreeGamesUrlPart, StringComparison.Ordinal) ? NoFreeGames : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// Answers every request with no assets except the free-games read, which Epic answers as unavailable.
    /// </summary>
    private sealed class FreeGamesUnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.ToString().Contains(FreeGamesUrlPart, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// Answers every request with no assets except one, which fails the way HttpClient reports its own
    /// timeout: a canceled task whose inner exception is the timeout.
    /// </summary>
    private sealed class TimingOutHandler : HttpMessageHandler
    {
        private readonly int _timeOutOnCall;
        private int _calls;

        public TimingOutHandler(int timeOutOnCall)
        {
            _timeOutOnCall = timeOutOnCall;
        }

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == _timeOutOnCall)
            {
                throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
                    new TimeoutException());
            }

            var body = request.RequestUri!.ToString().Contains(FreeGamesUrlPart, StringComparison.Ordinal) ? NoFreeGames : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
