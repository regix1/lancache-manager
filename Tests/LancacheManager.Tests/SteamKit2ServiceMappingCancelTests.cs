using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class SteamKit2ServiceMappingCancelTests
{
    [Fact]
    public async Task InitializeAsync_ThrowsWhenCanceledDuringDepotMappingLoadAsync()
    {
        using ServiceHarness harness = new(NullLogger<SteamKit2Service>.Instance);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        MethodInfo initializeMethod = typeof(SteamKit2Service)
            .GetMethod("InitializeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => (Task)initializeMethod.Invoke(harness.Service, [cts.Token])!);

        bool initialized = (bool)CacheScanGateHarness.GetField(harness.Service, "_initialized")!;
        Assert.False(initialized);
    }

    [Fact]
    public async Task PrepareForScanAsync_SkipsBackgroundCountWhenCanceledAsync()
    {
        using CancellationTokenSource runCts = new();
        using CancellationTokenSource waitCts = new();
        ScopeCallTracker? scopeTracker = null;
        int armed = 0;
        CapturingLogger<SteamKit2Service> logger = new()
        {
            OnLogged = entry =>
            {
                if (entry.Level == LogLevel.Information && Interlocked.Exchange(ref armed, 0) == 1)
                {
                    scopeTracker?.Arm();
                    runCts.Cancel();
                }
            }
        };

        using ServiceHarness harness = new(logger, inner =>
        {
            scopeTracker = new ScopeCallTracker(inner);
            return scopeTracker;
        });

        harness.State.UpdateState(saved => saved.LastPicsChangeNumber = 100);
        Volatile.Write(ref armed, 1);

        MethodInfo prepareMethod = typeof(SteamKit2Service)
            .GetMethod("PrepareForScanAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => (Task)prepareMethod.Invoke(harness.Service, [false, runCts.Token])!);

        await Task.WhenAny(
            scopeTracker!.BackgroundCountEntered.Task,
            Task.Delay(TimeSpan.FromMilliseconds(300), waitCts.Token));

        Assert.False(
            scopeTracker.BackgroundCountEntered.Task.IsCompleted,
            "Background depot count task started after PrepareForScanAsync was canceled.");
    }

    internal sealed class ServiceHarness : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "steam-mapping-cancel-tests",
            Guid.NewGuid().ToString("N"));
        private readonly HttpClient _httpClient = new();
        private readonly SteamService _steam;
        private readonly ServiceProvider _services;

        public StateService State { get; }
        public SteamKit2Service Service { get; }

        public ServiceHarness(
            ILogger<SteamKit2Service> logger,
            Func<IServiceScopeFactory, IServiceScopeFactory>? wrapScopes = null)
        {
            Directory.CreateDirectory(_root);
            DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"steam_mapping_cancel_{Guid.NewGuid():N}")
                .Options;
            ServiceCollection collection = new();
            collection.AddScoped(_ => new AppDbContext(dbOptions));
            _services = collection.BuildServiceProvider();

            IServiceScopeFactory rawScopes = _services.GetRequiredService<IServiceScopeFactory>();
            IServiceScopeFactory scopes = wrapScopes is not null ? wrapScopes(rawScopes) : rawScopes;

            (IPathResolver paths, SecureStateEncryptionService encryption, SteamAuthStorageService storage) =
                OperationRepairTests.StateParts(_root);
            State = new StateService(
                NullLogger<StateService>.Instance,
                paths,
                encryption,
                storage);
            IHttpClientFactory clients = DispatchProxy.Create<IHttpClientFactory, NullReturningProxy>();
            _steam = new SteamService(_httpClient, NullLogger<SteamService>.Instance);
            Service = new SteamKit2Service(
                logger,
                scopes,
                _steam,
                new PicsDataService(NullLogger<PicsDataService>.Instance, rawScopes, paths, State),
                State,
                clients,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, storage),
                storage,
                DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
                new PrefillCacheService(new TestDbContextFactory(dbOptions), NullLogger<PrefillCacheService>.Instance));
        }

        public void Dispose()
        {
            Service.Dispose();
            _steam.Dispose();
            _httpClient.Dispose();
            _services.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private sealed class ScopeCallTracker(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _armed;

        public TaskCompletionSource<bool> BackgroundCountEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public IServiceScope CreateScope()
        {
            if (Volatile.Read(ref _armed) == 1)
            {
                BackgroundCountEntered.TrySetResult(true);
            }

            return inner.CreateScope();
        }
    }
}
