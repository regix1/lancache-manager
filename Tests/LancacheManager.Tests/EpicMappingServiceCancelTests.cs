using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class EpicMappingServiceCancelTests
{
    [Fact]
    public async Task InitializeAsync_CancelsStartupReconnectDelayWhenServiceStopsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "epic-init-cancel", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using CancellationTokenSource testCts = new();
            AuthCredentialFormatTests.TempDirPathResolver paths = new(root);
            ApiKeyService keys = new(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths);
            SecureStateEncryptionService encryption = new(
                DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                keys,
                NullLogger<SecureStateEncryptionService>.Instance);
            EpicAuthStorageService storage = new(NullLogger<EpicAuthStorageService>.Instance, paths, encryption);
            storage.SaveAuthData(new EpicAuthData { RefreshToken = "refresh", DisplayName = "owner" });

            int httpCalls = 0;
            EpicSignInMappingTests.Handler handler = new()
            {
                Before = (_, _) =>
                {
                    Interlocked.Increment(ref httpCalls);
                    return Task.CompletedTask;
                }
            };
            using HttpClient http = new(handler);
            DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"epic_init_cancel_{Guid.NewGuid():N}")
                .Options;
            UnifiedOperationTracker tracker = new(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);
            using ServiceProvider services = new ServiceCollection()
                .AddSingleton<IOperationConflictChecker>(
                    OperationConflictTestServices.Create(tracker, NullLogger<OperationConflictChecker>.Instance))
                .BuildServiceProvider();
            using EpicMappingService service = new(
                NullLogger<EpicMappingService>.Instance,
                new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
                storage,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new TestDbContextFactory(options),
                tracker,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IStateService, NullReturningProxy>());

            MethodInfo initializeMethod = typeof(EpicMappingService)
                .GetMethod("InitializeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            CancellationTokenSource serviceCts = (CancellationTokenSource)typeof(EpicMappingService)
                .GetField("_cancellationTokenSource", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)!;
            TaskCompletionSource<bool> reconnectCompleted = (TaskCompletionSource<bool>)typeof(EpicMappingService)
                .GetField("_startupAutoReconnectCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(service)!;

            await (Task)initializeMethod.Invoke(service, [testCts.Token])!;
            await Task.Delay(TimeSpan.FromMilliseconds(500), testCts.Token);
            Assert.False(reconnectCompleted.Task.IsCompleted);

            serviceCts.Cancel();

            Task finished = await Task.WhenAny(
                reconnectCompleted.Task,
                Task.Delay(TimeSpan.FromMilliseconds(1500), testCts.Token));
            Assert.Same(reconnectCompleted.Task, finished);
            Assert.Equal(0, Volatile.Read(ref httpCalls));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Both read before either saves, unless one waits for the other. Each of the two brings a row the other has too.
    /// </summary>
    [Theory]
    [InlineData("names")]
    [InlineData("paths")]
    [InlineData("well-known")]
    public async Task TwoMergesAtOnceStoreBothSetsAsync(string merge)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        TestDbContextFactory contexts = new(new DbContextOptionsBuilder<AppDbContext>(database.Options)
            .AddInterceptors(new SavesThatMeet()).Options);
        using IntegrationFixture logins = new();
        using HttpClient http = new();
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using EpicMappingService service = new(
            NullLogger<EpicMappingService>.Instance,
            new EpicApiDirectClient(http, NullLogger<EpicApiDirectClient>.Instance),
            logins.Epic,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            contexts,
            DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
            services.GetRequiredService<IServiceScopeFactory>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>());
        Task MergeAsync(string own) => merge switch
        {
            "names" => service.MergeOwnedGamesAsync(
                [new OwnedGame { AppId = "shared", Name = "Shared" }, new OwnedGame { AppId = own, Name = own }], "session"),
            "paths" => service.MergeCdnPatternsAsync(
            [
                new CdnInfo { AppId = "shared", Name = "Shared", CdnHost = "cdn", ChunkBaseUrl = "/Builds/shared" },
                new CdnInfo { AppId = own, Name = own, CdnHost = "cdn", ChunkBaseUrl = $"/Builds/{own}" }
            ]),
            _ => service.EnsureWellKnownPatternsAsync()
        };

        await Task.WhenAll(MergeAsync("first"), MergeAsync("second")).WaitAsync(TimeSpan.FromSeconds(30));

        await using AppDbContext db = database.Factory.CreateDbContext();
        List<string> names = await db.EpicGameMappings.Select(game => game.AppId).OrderBy(id => id).ToListAsync();
        List<string> paths = await db.EpicCdnPatterns.Select(pattern => pattern.AppId).OrderBy(id => id).ToListAsync();
        List<string> both = ["first", "second", "shared"];
        Assert.Equal(merge switch { "names" => both, "paths" => [], _ => ["UnrealEngineLauncher"] }, names);
        Assert.Equal(merge switch { "names" => [], "paths" => both, _ => ["UnrealEngineLauncher"] }, paths);
    }

    [Theory]
    [InlineData("sign-in")]
    [InlineData("refresh")]
    public async Task AnAccountDeletedWhileItsGamesAreReadEndsTheCardAsCanceledWithoutANumberAsync(string run)
    {
        using EpicTokenWriteTests.RenewalRig rig = new();
        rig.Handler.OnLibrary = () =>
            rig.Storage.ClearAccountLoginsAsync(new HashSet<Guid> { rig.Owner.AccountId!.Value }, CancellationToken.None);

        if (run == "sign-in")
        {
            EpicLoginUrlResponse start = await rig.Service.GetAuthorizationUrl(rig.Owner);
            await rig.Service.OnAuthCodeReceivedAsync("code", caller: rig.Owner, attemptId: start.AttemptId);
        }
        else
        {
            Assert.True(rig.Service.TryStartRefresh());
        }
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => rig.Endings.Count > 0);

        ScheduledRunCompleteEvent ending = Assert.Single(rig.Endings);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Null(ending.Error);
        Assert.DoesNotContain("count", ending.Context?.Keys ?? Enumerable.Empty<string>());
        Assert.False(rig.Service.IsAuthenticated);
        Assert.Equal(0, rig.Service.GamesDiscovered);
        Assert.Null(rig.StoredToken());
        Assert.Equal(0, rig.Storage.GetAuthData().GamesDiscovered);
        await rig.AssertLoginIsFreeAsync();
    }

    /// <summary>Holds each save until a second one is there too, or for one second when none comes.</summary>
    private sealed class SavesThatMeet : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _saves;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saves) == 2) _met.TrySetResult();
            await Task.WhenAny(_met.Task, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
            return result;
        }
    }
}
