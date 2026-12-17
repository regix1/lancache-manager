using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class SteamKit2ServiceWaitCancelTests
{
    [Fact]
    public async Task WaitWithTimeoutAsync_CancelsSourceWithCallerTokenWhenCanceledAsync()
    {
        using var harness = new ServiceHarness();
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();

        Task waitTask = (Task)SteamSessionPolicyTests.Invoke(
            harness.Service, "WaitWithTimeoutAsync", source, TimeSpan.FromSeconds(30), cancel.Token, "Steam connect")!;
        await cancel.CancelAsync();

        OperationCanceledException waitCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
        Assert.Equal(cancel.Token, waitCanceled.CancellationToken);

        OperationCanceledException sourceCanceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.Task);
        Assert.Equal(cancel.Token, sourceCanceled.CancellationToken);
    }

    [Fact]
    public async Task WaitWithTimeoutAsync_TimesOutAndCancelsSourceWhenCallerNotCanceledAsync()
    {
        using var harness = new ServiceHarness();
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();

        Task waitTask = (Task)SteamSessionPolicyTests.Invoke(
            harness.Service, "WaitWithTimeoutAsync", source, TimeSpan.FromMilliseconds(50), cancel.Token, "Steam connect")!;

        await Assert.ThrowsAsync<TimeoutException>(() => waitTask);
        Assert.True(source.Task.IsCanceled);
    }

    private sealed class ServiceHarness : IDisposable
    {
        private readonly string _root = Path.Combine(
            Path.GetTempPath(),
            "steam-wait-cancel-tests",
            Guid.NewGuid().ToString("N"));
        private readonly HttpClient _httpClient = new();
        private readonly SteamService _steam;
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

        public SteamKit2Service Service { get; }

        public ServiceHarness()
        {
            Directory.CreateDirectory(_root);
            (IPathResolver paths, SecureStateEncryptionService encryption, SteamAuthStorageService storage) =
                OperationRepairTests.StateParts(_root);
            var state = new StateService(
                NullLogger<StateService>.Instance,
                paths,
                encryption,
                storage);
            IServiceScopeFactory scopes = _services.GetRequiredService<IServiceScopeFactory>();
            IHttpClientFactory clients = DispatchProxy.Create<IHttpClientFactory, NullReturningProxy>();
            _steam = new SteamService(_httpClient, NullLogger<SteamService>.Instance);
            Service = new SteamKit2Service(
                NullLogger<SteamKit2Service>.Instance,
                scopes,
                _steam,
                new PicsDataService(NullLogger<PicsDataService>.Instance, scopes, paths, state),
                state,
                clients,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                new SteamWebApiService(NullLogger<SteamWebApiService>.Instance, clients, storage),
                storage,
                DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
                null!);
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
}
