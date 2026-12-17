using System.Data.Common;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

// API key rotation clears the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ConcurrentBulkDeleteFamilyTests
{
    [Fact]
    public async Task RotatingApiKeyWhileTwoAccountsAreDeletedElsewhere_DeletesTheRestWithoutKeptNoticeAndAuditsEachOnceAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(scene.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        List<UserAccount> members = Enumerable.Range(0, 4)
            .Select(index => SignInModeScene.Account(Guid.NewGuid(), $"member-{index}", SessionType.User, mainAdmin: false))
            .ToList();
        await scene.SeedAsync([owner, .. members]);
        foreach (UserAccount member in members)
        {
            scene.Logins.Storage.SaveSavedLogin(member.Id, scene.Logins.Credentials());
            Assert.True(File.Exists(scene.Logins.SavedPath(member.Id)));
        }

        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        int deleteLoads = 0;
        // Load 1 is the ownership check in ApiKeysController.RegenerateApiKeyAsync; loads 2..N are the delete attempts.
        (IDbContextFactory<AppDbContext> watchedContexts, _) = scene.WatchAccountLoads(async load =>
        {
            if (load == 1)
            {
                return;
            }

            int attempt = load - 1;
            deleteLoads = attempt;
            if (attempt <= 2)
            {
                await scene.DeleteElsewhereAsync(members[attempt - 1].Id);
            }
        });
        ApiKeysController controller = scene.Rotation(ownerSession, contexts: watchedContexts);

        IActionResult actionResult = await controller.RegenerateApiKeyAsync();

        OkObjectResult ok = Assert.IsType<OkObjectResult>(actionResult);
        ApiKeyRegenerateResponse body = Assert.IsType<ApiKeyRegenerateResponse>(ok.Value);
        Assert.True(body.Success);
        Assert.Null(body.StageKey);
        Assert.Equal(3, deleteLoads);

        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<Guid> remainingIds = await read.UserAccounts.Select(account => account.Id).ToListAsync();
        Assert.Equal([owner.Id], remainingIds);

        foreach (UserAccount keptForRotation in members.Skip(2))
        {
            Assert.False(File.Exists(scene.Logins.SavedPath(keptForRotation.Id)));
        }

        List<Guid?> auditedIds = await read.IdentityAuditEntries
            .Where(entry => entry.Event == IdentityAuditEvent.AccountDeleted)
            .Select(entry => entry.TargetAccountId)
            .ToListAsync();
        Assert.Equal(
            members.Skip(2).Select(account => (Guid?)account.Id).Order(),
            auditedIds.Order());
    }

    [Fact]
    public async Task RotatingApiKeyWhileAnAccountIsAddedBeforeRetry_DeletesTheAddedAccountAndItsSavedLoginAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(scene.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        List<UserAccount> members = Enumerable.Range(0, 2)
            .Select(index => SignInModeScene.Account(Guid.NewGuid(), $"member-{index}", SessionType.User, mainAdmin: false))
            .ToList();
        await scene.SeedAsync([owner, .. members]);

        UserAccount added = SignInModeScene.Account(Guid.NewGuid(), "added-member", SessionType.User, mainAdmin: false);
        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        // Load 1 is the ownership check; load 2 is the first delete attempt.
        (IDbContextFactory<AppDbContext> watchedContexts, _) = scene.WatchAccountLoads(async load =>
        {
            if (load != 2)
            {
                return;
            }

            await scene.DeleteElsewhereAsync(members[0].Id);
            await scene.SeedAsync(added);
            scene.Logins.Storage.SaveSavedLogin(added.Id, scene.Logins.Credentials());
            Assert.True(File.Exists(scene.Logins.SavedPath(added.Id)));
        });
        ApiKeysController controller = scene.Rotation(ownerSession, contexts: watchedContexts);

        IActionResult actionResult = await controller.RegenerateApiKeyAsync();

        OkObjectResult ok = Assert.IsType<OkObjectResult>(actionResult);
        ApiKeyRegenerateResponse body = Assert.IsType<ApiKeyRegenerateResponse>(ok.Value);
        Assert.True(body.Success);
        Assert.Null(body.StageKey);

        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<Guid> remainingIds = await read.UserAccounts.Select(account => account.Id).ToListAsync();
        Assert.Equal([owner.Id], remainingIds);
        Assert.False(File.Exists(scene.Logins.SavedPath(added.Id)));
    }

    [Fact]
    public async Task RotatingApiKeyWhileThreeAccountsAreDeletedElsewhere_ReturnsAccountsKeptAndWritesNoAuditAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(scene.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        List<UserAccount> members = Enumerable.Range(0, 4)
            .Select(index => SignInModeScene.Account(Guid.NewGuid(), $"member-{index}", SessionType.User, mainAdmin: false))
            .ToList();
        await scene.SeedAsync([owner, .. members]);

        UserSession ownerSession = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
        int deleteLoads = 0;
        // Load 1 is the ownership check; loads 2..4 are the three delete attempts.
        (IDbContextFactory<AppDbContext> watchedContexts, _) = scene.WatchAccountLoads(async load =>
        {
            if (load == 1)
            {
                return;
            }

            int attempt = load - 1;
            deleteLoads = attempt;
            await scene.DeleteElsewhereAsync(members[attempt - 1].Id);
        });
        ApiKeysController controller = scene.Rotation(ownerSession, contexts: watchedContexts);

        IActionResult actionResult = await controller.RegenerateApiKeyAsync();

        OkObjectResult ok = Assert.IsType<OkObjectResult>(actionResult);
        ApiKeyRegenerateResponse body = Assert.IsType<ApiKeyRegenerateResponse>(ok.Value);
        Assert.True(body.Success);
        Assert.Equal("management.auth.rotatedModal.accountsKept", body.StageKey);
        Assert.Equal(3, deleteLoads);

        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<Guid> remainingIds = await read.UserAccounts.Select(account => account.Id).ToListAsync();
        Assert.Equal(
            new[] { owner.Id, members[3].Id }.Order(),
            remainingIds.Order());

        List<Guid?> auditedIds = await read.IdentityAuditEntries
            .Where(entry => entry.Event == IdentityAuditEvent.AccountDeleted)
            .Select(entry => entry.TargetAccountId)
            .ToListAsync();
        Assert.Empty(auditedIds);
    }

    [Fact]
    public async Task ReconcilingNamelessDetectionRowsDuringConcurrentDelete_SucceedsAndKeepsNamedRowsAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        string root = Path.Combine(Path.GetTempPath(), "lcm-reconcile-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            DateTime now = DateTime.UtcNow;
            long firstNamelessId;
            await using (AppDbContext seed = database.Factory.CreateDbContext())
            {
                var firstNameless = new CachedGameDetection
                {
                    SteamAppId = 0,
                    EpicAppId = null,
                    Service = "xbox",
                    GameName = "",
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                };
                var secondNameless = new CachedGameDetection
                {
                    SteamAppId = 0,
                    EpicAppId = null,
                    Service = null,
                    GameName = "",
                    LastDetectedUtc = now,
                    CreatedAtUtc = now
                };
                seed.CachedGameDetections.AddRange(
                    firstNameless,
                    secondNameless,
                    new CachedGameDetection
                    {
                        SteamAppId = 0,
                        EpicAppId = null,
                        Service = "xbox",
                        GameName = "Halo Infinite",
                        XboxAppId = "9N1",
                        CacheFilesFound = 2,
                        TotalSizeBytes = 2048,
                        LastDetectedUtc = now,
                        CreatedAtUtc = now
                    },
                    new CachedGameDetection
                    {
                        SteamAppId = 730,
                        EpicAppId = null,
                        Service = "steam",
                        GameName = "Counter-Strike 2",
                        CacheFilesFound = 4,
                        TotalSizeBytes = 4096,
                        LastDetectedUtc = now,
                        CreatedAtUtc = now
                    });
                await seed.SaveChangesAsync();
                firstNamelessId = firstNameless.Id;
            }

            bool concurrentDeleteRan = false;
            Func<DbCommand, CancellationToken, Task> onDelete = async (command, cancellationToken) =>
            {
                if (concurrentDeleteRan
                    || !command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                    || !command.CommandText.Contains("\"CachedGameDetections\"", StringComparison.Ordinal))
                {
                    return;
                }

                concurrentDeleteRan = true;
                await using AppDbContext other = database.Factory.CreateDbContext();
                await other.CachedGameDetections
                    .Where(row => row.Id == firstNamelessId)
                    .ExecuteDeleteAsync(cancellationToken);
            };
            var gate = new CleanupCommandGate
            {
                NonQueryStarting = onDelete,
                ReaderStarting = onDelete
            };
            DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
                .AddInterceptors(gate)
                .Options;

            var contexts = new TestDbContextFactory(interceptedOptions);
            var pathResolver = new AuthCredentialFormatTests.TempDirPathResolver(root);
            IConfiguration configuration = new ConfigurationBuilder().Build();
            var datasourceService = new DatasourceService(
                configuration, pathResolver, NullLogger<DatasourceService>.Instance);
            var detectionStore = new GameCacheDetectionDataService(
                contexts, NullLogger<GameCacheDetectionDataService>.Instance);
            using var detectionService = new GameCacheDetectionService(
                NullLogger<GameCacheDetectionService>.Instance,
                pathResolver,
                operationStateService: null!,
                contexts,
                detectionStore,
                new EvictedDetectionPreservationService(),
                new UnknownGameResolutionService(contexts, NullLogger<UnknownGameResolutionService>.Instance),
                rustProcessHelper: null!,
                notifications: null!,
                datasourceService,
                new DatasourceCapabilityService(datasourceService),
                operationTracker: null!,
                CacheScanGateHarness.Idle(),
                new StateService(NullLogger<StateService>.Instance, pathResolver, null!, null!),
                conflictChecker: null!,
                battleNetStartupPass: new BattleNetMappingStartupResolveService(
                    new BattleNetMappingService(
                        contexts,
                        notifications: null!,
                        operationTracker: null!,
                        NullLogger<BattleNetMappingService>.Instance),
                    NullLogger<BattleNetMappingStartupResolveService>.Instance));

            await detectionService.ReconcileDetectionDataAsync();

            Assert.True(concurrentDeleteRan);
            await using AppDbContext check = database.Factory.CreateDbContext();
            Assert.False(await check.CachedGameDetections.AnyAsync(row => row.GameName == ""));
            Assert.True(await check.CachedGameDetections.AnyAsync(
                row => row.SteamAppId == 0 && row.EpicAppId == null && row.Service == "xbox" && row.GameName == "Halo Infinite"));
            Assert.True(await check.CachedGameDetections.AnyAsync(row => row.SteamAppId == 730));
            Assert.True(await check.CachedDetectionSummaries.AnyAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PruneEvictionScanCheckpointsWhenResetDeletesRowsConcurrently_SucceedsAndMaintainRepairsStillClaimsRepairAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        string root = Path.Combine(Path.GetTempPath(), "lcm-prune-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            DateTime now = DateTime.UtcNow;
            Guid oldDeletedByResetId = Guid.NewGuid();
            Guid oldRemainingId = Guid.NewGuid();
            Guid retainedId = Guid.NewGuid();
            Guid recentId = Guid.NewGuid();
            Guid unfinalizedId = Guid.NewGuid();
            Guid repairId = Guid.NewGuid();

            await using (AppDbContext seed = database.Factory.CreateDbContext())
            {
                seed.EvictionScanCheckpoints.AddRange(
                    new EvictionScanCheckpoint
                    {
                        OperationId = oldDeletedByResetId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = now.AddHours(-72)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = oldRemainingId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = now.AddHours(-72)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = retainedId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = now.AddHours(-72)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = recentId,
                        StartedAtUtc = now.AddHours(-2),
                        FinalizedAtUtc = now.AddHours(-1)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = unfinalizedId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = null
                    });
                await seed.SaveChangesAsync();
            }

            StateService state = StateTestMethods.CreateStateService(Path.Combine(root, "state"));
            state.SetSetupCompleted(true);
            state.SaveOperationRepairs(
            [
                new OperationRepair
                {
                    Id = repairId,
                    Type = OperationType.EvictionScan,
                    Name = "Eviction scan",
                    StartedAt = now.AddHours(-73),
                    Phase = OperationRepairPhase.Repairing,
                    Outcome = OperationStatus.Failed,
                    Error = "signalr.generic.interruptedByRestart",
                    Sources =
                    [
                        new OperationRepairSource
                        {
                            Datasource = "alpha",
                            LogRoot = Path.Combine(root, "logs"),
                            CacheRoot = Path.Combine(root, "cache"),
                            KeyScheme = "steam"
                        }
                    ],
                    EvictionScanId = retainedId,
                    EvictionScan = new EvictionScanRepair()
                }
            ]);

            bool concurrentDeleteRan = false;
            Func<DbCommand, CancellationToken, Task> onDelete = async (command, cancellationToken) =>
            {
                if (concurrentDeleteRan
                    || !command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                    || !command.CommandText.Contains("\"EvictionScanCheckpoints\"", StringComparison.Ordinal))
                {
                    return;
                }

                concurrentDeleteRan = true;
                await using AppDbContext other = database.Factory.CreateDbContext();
                await other.EvictionScanCheckpoints
                    .Where(checkpoint => checkpoint.OperationId == oldDeletedByResetId)
                    .ExecuteDeleteAsync(cancellationToken);
            };
            var gate = new CleanupCommandGate
            {
                NonQueryStarting = onDelete,
                ReaderStarting = onDelete
            };
            DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
                .AddInterceptors(gate)
                .Options;
            var interceptedContexts = new TestDbContextFactory(interceptedOptions);

            await using ServiceProvider services = new ServiceCollection()
                .AddScoped(_ => interceptedContexts.CreateDbContext())
                .BuildServiceProvider();
            using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
            var appliedRepair = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            var owner = new PruneTestingOperationStateService(
                NullLogger<OperationStateService>.Instance,
                new ConfigurationBuilder().Build(),
                state,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                processManager,
                tracker,
                appliedRepair);

            await owner.StartAsync(CancellationToken.None);
            try
            {
                await owner.RunMaintenanceAsync(CancellationToken.None);
                Guid claimedId = await appliedRepair.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(repairId, claimedId);
            }
            finally
            {
                await owner.StopAsync(CancellationToken.None);
                owner.Dispose();
            }

            Assert.True(concurrentDeleteRan);
            await using AppDbContext check = database.Factory.CreateDbContext();
            List<Guid> remainingIds = await check.EvictionScanCheckpoints
                .Select(checkpoint => checkpoint.OperationId)
                .ToListAsync();
            Assert.Equal(
                new[] { retainedId, recentId, unfinalizedId }.Order(),
                remainingIds.Order());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PruneEvictionScanCheckpointsWithEmptyRetainedSet_DeletesEveryOldFinalizedRowAndKeepsRecentAndUnfinalizedAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        string root = Path.Combine(Path.GetTempPath(), "lcm-prune-empty-retained-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            DateTime now = DateTime.UtcNow;
            Guid oldDeletedByResetId = Guid.NewGuid();
            Guid oldRemainingId = Guid.NewGuid();
            Guid recentId = Guid.NewGuid();
            Guid unfinalizedId = Guid.NewGuid();

            await using (AppDbContext seed = database.Factory.CreateDbContext())
            {
                seed.EvictionScanCheckpoints.AddRange(
                    new EvictionScanCheckpoint
                    {
                        OperationId = oldDeletedByResetId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = now.AddHours(-72)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = oldRemainingId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = now.AddHours(-72)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = recentId,
                        StartedAtUtc = now.AddHours(-2),
                        FinalizedAtUtc = now.AddHours(-1)
                    },
                    new EvictionScanCheckpoint
                    {
                        OperationId = unfinalizedId,
                        StartedAtUtc = now.AddHours(-73),
                        FinalizedAtUtc = null
                    });
                await seed.SaveChangesAsync();
            }

            bool concurrentDeleteRan = false;
            Func<DbCommand, CancellationToken, Task> onDelete = async (command, cancellationToken) =>
            {
                if (concurrentDeleteRan
                    || !command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                    || !command.CommandText.Contains("\"EvictionScanCheckpoints\"", StringComparison.Ordinal))
                {
                    return;
                }

                concurrentDeleteRan = true;
                await using AppDbContext other = database.Factory.CreateDbContext();
                await other.EvictionScanCheckpoints
                    .Where(checkpoint => checkpoint.OperationId == oldDeletedByResetId)
                    .ExecuteDeleteAsync(cancellationToken);
            };
            var gate = new CleanupCommandGate
            {
                NonQueryStarting = onDelete,
                ReaderStarting = onDelete
            };
            DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>(database.Options)
                .AddInterceptors(gate)
                .Options;
            var interceptedContexts = new TestDbContextFactory(interceptedOptions);

            await using ServiceProvider services = new ServiceCollection()
                .AddScoped(_ => interceptedContexts.CreateDbContext())
                .BuildServiceProvider();
            using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
            StateService state = StateTestMethods.CreateStateService(Path.Combine(root, "state"));
            using var owner = new PruneTestingOperationStateService(
                NullLogger<OperationStateService>.Instance,
                new ConfigurationBuilder().Build(),
                state,
                services.GetRequiredService<IServiceScopeFactory>(),
                DispatchProxy.Create<IHostApplicationLifetime, NullReturningProxy>(),
                processManager,
                tracker,
                new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously));

            await owner.RunPruneAsync(now.AddHours(-48), new HashSet<Guid>(), CancellationToken.None);

            Assert.True(concurrentDeleteRan);
            await using AppDbContext check = database.Factory.CreateDbContext();
            List<Guid> remainingIds = await check.EvictionScanCheckpoints
                .Select(checkpoint => checkpoint.OperationId)
                .ToListAsync();
            Assert.Equal(
                new[] { recentId, unfinalizedId }.Order(),
                remainingIds.Order());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class PruneTestingOperationStateService : OperationStateService
    {
        private readonly TaskCompletionSource<Guid> _appliedRepair;

        public PruneTestingOperationStateService(
            ILogger<OperationStateService> logger,
            IConfiguration configuration,
            StateService stateService,
            IServiceScopeFactory scopes,
            IHostApplicationLifetime applicationLifetime,
            ProcessManager processManager,
            IUnifiedOperationTracker operationTracker,
            TaskCompletionSource<Guid> appliedRepair)
            : base(logger, configuration, stateService, scopes, applicationLifetime, processManager, operationTracker)
        {
            _appliedRepair = appliedRepair;
        }

        // Prevent the background loop from running before the test triggers MaintainRepairsAsync directly.
        protected override TimeSpan StartupDelay => TimeSpan.FromHours(1);

        protected override Task RestoreOwnerAsync(OperationRepair repair, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        protected override Task ClearOrphanedCorruptionPresentationAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;

        protected override Task ApplyRepairAsync(OperationRepair repair, CancellationToken cancellationToken)
        {
            _appliedRepair.TrySetResult(repair.Id);
            return Task.CompletedTask;
        }

        internal Task RunMaintenanceAsync(CancellationToken cancellationToken) =>
            ExecuteWorkAsync(cancellationToken);

        internal Task RunPruneAsync(DateTime cutoff, IReadOnlySet<Guid> retainedScanIds, CancellationToken cancellationToken) =>
            PruneEvictionScanCheckpointsAsync(cutoff, retainedScanIds, cancellationToken);
    }
}
