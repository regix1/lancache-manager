using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A signed-out Epic scheduled run still attempts to name downloads against stored patterns.
/// When that database read fails, the run must end failed rather than skipped as not signed in.
/// </summary>
public sealed class EpicSignedOutResolveFailureTests
{
    [Fact]
    public async Task SignedOutRunWhoseDownloadNamingFailsEndsFailedAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "epic-signed-out-resolve-fail", Guid.NewGuid().ToString("N"));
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

            Assert.True(dbContexts.Calls > 0, "ResolveDownloadsAsync never queried the database.");

            OperationRun run = Assert.Single(tracker.GetRuns().Runs);
            object? completedEvent = Assert.Single(
                recorder.Invocations
                    .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyOperationFailedAsync)
                        && call.Args.Length >= 2
                        && string.Equals(call.Args[0] as string, SignalREvents.EpicMappingComplete, StringComparison.Ordinal))
                    .Select(call => call.Args[1]));
            JsonElement complete = JsonSerializer.SerializeToElement(
                completedEvent,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            bool success = complete.GetProperty("success").GetBoolean();
            bool skipped = complete.TryGetProperty("skipped", out JsonElement skippedElement) && skippedElement.GetBoolean();
            string? stageKey = complete.TryGetProperty("stageKey", out JsonElement stageElement) ? stageElement.GetString() : null;

            Assert.Equal("failed", run.Status);
            Assert.False(success);
            Assert.False(skipped);
            Assert.Equal("signalr.epicMapping.failed", stageKey);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
