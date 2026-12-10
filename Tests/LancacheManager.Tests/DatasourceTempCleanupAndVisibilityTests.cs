using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DatasourceTempCleanupAndVisibilityTests
{
    [Fact]
    public async Task StartupCleansStalePurgeAndRepairTempFilesAcrossDatasourcesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lm-ds-temp-cleanup-{Guid.NewGuid():N}");
        var logsDir = Path.Combine(root, "logs");
        var cacheDir = Path.Combine(root, "cache");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(cacheDir);

        var stalePurge = Path.Combine(logsDir, ".lancache-purge-12345.tmp");
        var freshPurge = Path.Combine(logsDir, ".lancache-purge-67890.tmp");
        var unrelatedLogTmp = Path.Combine(logsDir, "other-tool.tmp");
        var staleRepair = Path.Combine(cacheDir, ".lancache-repair-12345.tmp");
        var freshRepair = Path.Combine(cacheDir, ".lancache-repair-67890.tmp");
        var unrelatedCacheTmp = Path.Combine(cacheDir, "unrelated.tmp");

        await File.WriteAllTextAsync(stalePurge, "stale");
        await File.WriteAllTextAsync(freshPurge, "fresh");
        await File.WriteAllTextAsync(unrelatedLogTmp, "keep");
        await File.WriteAllTextAsync(staleRepair, "stale");
        await File.WriteAllTextAsync(freshRepair, "fresh");
        await File.WriteAllTextAsync(unrelatedCacheTmp, "keep");

        var oldWriteTime = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(stalePurge, oldWriteTime);
        File.SetLastWriteTimeUtc(unrelatedLogTmp, oldWriteTime);
        File.SetLastWriteTimeUtc(staleRepair, oldWriteTime);
        File.SetLastWriteTimeUtc(unrelatedCacheTmp, oldWriteTime);

        var envKeys = new[]
        {
            "LanCache__DataSources__0__Name",
            "LanCache__DataSources__0__CachePath",
            "LanCache__DataSources__0__LogPath",
            "LanCache__DataSources__0__Enabled"
        };
        var previous = envKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable, StringComparer.Ordinal);

        try
        {
            Environment.SetEnvironmentVariable("LanCache__DataSources__0__Name", "default");
            Environment.SetEnvironmentVariable("LanCache__DataSources__0__CachePath", cacheDir);
            Environment.SetEnvironmentVariable("LanCache__DataSources__0__LogPath", logsDir);
            Environment.SetEnvironmentVariable("LanCache__DataSources__0__Enabled", "true");

            using var host = new EndpointAuthorizationHost();
            using var client = host.Application.CreateClient();
            await host.AssertIsolationAsync(client);

            Assert.False(File.Exists(stalePurge), "Stale log purge temp file should be cleaned on startup.");
            Assert.False(File.Exists(staleRepair), "Stale cache repair temp file should be cleaned on startup.");
            Assert.True(File.Exists(freshPurge), "Recent log purge temp file should be spared.");
            Assert.True(File.Exists(freshRepair), "Recent cache repair temp file should be spared.");
            Assert.True(File.Exists(unrelatedLogTmp), "Unrelated log temp file should not be deleted.");
            Assert.True(File.Exists(unrelatedCacheTmp), "Unrelated cache temp file should not be deleted.");
        }
        finally
        {
            foreach (var (key, value) in previous)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task NonOwnerPrefillSessionPushesStillReachAdminGroupAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"non_owner_session_push_{Guid.NewGuid():N}")
            .Options;
        var owner = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "owner",
            PasswordHash = "unused",
            Role = SessionType.Admin,
            IsMainAdmin = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        var secondary = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = "secondary-admin",
            PasswordHash = "unused",
            Role = SessionType.Admin,
            IsMainAdmin = false,
            CreatedAtUtc = DateTime.UtcNow
        };
        var secondarySignIn = new UserSession
        {
            Id = Guid.NewGuid(),
            AccountId = secondary.Id,
            SessionType = secondary.Role,
            SessionTokenHash = Guid.NewGuid().ToString("N"),
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1),
            LastSeenAtUtc = DateTime.UtcNow
        };
        var daemonSessionId = Guid.NewGuid().ToString("N")[..16];

        await using (var seed = new AppDbContext(options))
        {
            seed.UserAccounts.AddRange(owner, secondary);
            seed.UserSessions.Add(secondarySignIn);
            seed.PrefillSessions.Add(new PrefillSession
            {
                SessionId = daemonSessionId,
                CreatedBySessionId = secondarySignIn.Id,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            await seed.SaveChangesAsync();
        }

        var sends = new List<((string Member, IReadOnlyList<string> Names) Target, string EventName)>();
        var hub = CacheDashboardRefreshTests.HubSending((target, eventName, _) =>
        {
            lock (sends)
            {
                sends.Add((target, eventName));
            }

            return Task.CompletedTask;
        });
        var notifications = new SignalRNotificationService(
            hub, null!, null!, null!, null!, null!,
            NullLogger<SignalRNotificationService>.Instance,
            new ServiceCollection().BuildServiceProvider());
        var (daemon, _, _) = PrefillCacheChangeTests.NewDaemon(options, notifications: notifications);
        var session = new DaemonSession
        {
            Id = daemonSessionId,
            UserId = secondarySignIn.Id,
            Status = DaemonSessionStatus.Active,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        daemon.InjectSession(session);

        await daemon.InvokeOnCredentialChallengeAsync(
            session, new CredentialChallenge { ChallengeId = "sec-challenge", CredentialType = "password" });

        Assert.Contains(sends, send =>
            send.EventName == SignalREvents.CredentialChallenge
            && send.Target.Names.Contains(DownloadHub.AdminGroup));
    }

    [Fact]
    public async Task ParkedRemovalAllowsManualLogProcessingWhileParkedDatabaseResetBlocksItAsync()
    {
        var (tracker, queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        using var detectionCts = new CancellationTokenSource();
        var detectionId = tracker.RegisterOperation(
            OperationType.GameDetection,
            "Game Detection",
            detectionCts);

        try
        {
            var parkedRemoval = await queue.EnqueueAsync(
                OperationType.ServiceRemoval,
                ConflictScope.Service("steam"),
                "Remove steam",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                CancellationToken.None,
                OperationRequestKey.Plain);
            Assert.Equal(OperationStartStatus.Queued, parkedRemoval.Status);

            var logId = Guid.NewGuid();
            var logWhileRemovalParked = await queue.EnqueueAsync(
                OperationType.LogProcessing,
                ConflictScope.Bulk(),
                "Process Logs",
                () => Task.FromResult<Guid?>(logId),
                CancellationToken.None,
                OperationRequestKey.Plain);
            Assert.Equal(OperationStartStatus.Started, logWhileRemovalParked.Status);
            Assert.Equal(logId, logWhileRemovalParked.OperationId);

            var parkedReset = await queue.EnqueueAsync(
                OperationType.DatabaseReset,
                ConflictScope.Bulk(),
                "Database Reset",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                CancellationToken.None,
                DatabaseResetRequestKey.EveryTable);
            Assert.Equal(OperationStartStatus.Queued, parkedReset.Status);

            var logWhileResetParked = await queue.EnqueueAsync(
                OperationType.LogProcessing,
                ConflictScope.Bulk(),
                "Process Logs",
                () => Task.FromResult<Guid?>(Guid.NewGuid()),
                CancellationToken.None,
                OperationRequestKey.Plain);
            Assert.Equal(OperationStartStatus.Queued, logWhileResetParked.Status);
        }
        finally
        {
            tracker.CompleteOperation(detectionId, success: true);
        }
    }
}
