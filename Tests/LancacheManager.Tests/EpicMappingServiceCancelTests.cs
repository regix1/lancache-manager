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
}
