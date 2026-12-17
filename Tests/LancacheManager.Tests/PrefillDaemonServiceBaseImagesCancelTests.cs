using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

[Collection(nameof(DatabaseResetCollection))]
public sealed class PrefillDaemonServiceBaseImagesCancelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryReplacePersistentImageAsync_CanceledTokenWhileLockHeld_ThrowsOperationCanceledException(bool holdLoginLock)
    {
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_images_cancel_{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        TestDbContextFactory database = new(dbOptions);
        PrefillSessionService sessionService = new(database, NullLogger<PrefillSessionService>.Instance);
        PrefillCacheService cacheService = new(database, NullLogger<PrefillCacheService>.Instance);
        RecordingContainerGateway gateway = new();
        using SteamDaemonService daemon = new(
            NullLogger<SteamDaemonService>.Instance,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            sessionService,
            cacheService,
            DispatchProxy.Create<IOptionsMonitor<PrefillNetworkOptions>, NullReturningProxy>(),
            new TestLancacheServerLocator(),
            new SingleContainerGatewayFactory(gateway));

        DateTime createdAt = DateTime.UtcNow;
        DaemonSession session = new()
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.Authenticated,
            CreatedAt = createdAt,
            LastLoginAt = createdAt,
            ExpiresAt = createdAt.AddDays(30),
            ContainerId = "container-a",
            ContainerName = "steam-daemon-persistent",
            ConfiguredImage = "ghcr.io/regix1/steam-prefill-daemon:latest",
            ImageId = "sha256:image-a",
            LoginSettled = true,
            Client = new FakeReconnectDaemonClient()
        };

        SemaphoreSlim heldLock = holdLoginLock ? session.LoginLock : session.RecoveryWork;
        Assert.True(heldLock.Wait(0));
        try
        {
            using CancellationTokenSource canceled = new();
            await canceled.CancelAsync();

            MethodInfo method = typeof(PrefillDaemonServiceBase).GetMethod(
                "TryReplacePersistentImageAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                (Task)method.Invoke(daemon, [session, session.ConfiguredImage, "sha256:image-b", canceled.Token])!);

            Assert.Equal(holdLoginLock ? 0 : 1, session.LoginLock.CurrentCount);
            Assert.Equal(holdLoginLock ? 1 : 0, session.RecoveryWork.CurrentCount);
        }
        finally
        {
            heldLock.Release();
            session.CancellationTokenSource.Dispose();
        }
    }
}
