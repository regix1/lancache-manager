using System.Diagnostics;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that <see cref="CacheClearingService.IsRsyncAvailableAsync"/> caches a positive result once
/// <c>which rsync</c> exits 0 and retries after a non-zero exit code or spawn exception.
/// </summary>
public sealed class CacheClearingRsyncAvailabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-rsync-avail-" + Guid.NewGuid().ToString("N"));

    public CacheClearingRsyncAvailabilityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TwoCalls_StartWhichRsyncOnceAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        (CacheClearingService service, CountingRustProcessHelper helper) = CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }));

        bool first = await service.IsRsyncAvailableAsync();
        bool second = await service.IsRsyncAvailableAsync();

        Assert.True(first);
        Assert.True(second);
        Assert.Equal(1, helper.Starts);
    }

    [Fact]
    public async Task SpawnFailure_ReturnsFalseAndRetriesNextCallAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int attempt = 0;
        (CacheClearingService service, CountingRustProcessHelper helper) = CreateService((_, _) =>
        {
            if (Interlocked.Increment(ref attempt) == 1)
            {
                throw new InvalidOperationException("failed to spawn which");
            }

            return Task.FromResult(new ProcessExecutionResult { ExitCode = 0 });
        });

        bool first = await service.IsRsyncAvailableAsync();
        bool second = await service.IsRsyncAvailableAsync();

        Assert.False(first);
        Assert.True(second);
        Assert.Equal(2, helper.Starts);
    }

    [Fact]
    public async Task NonZeroExitCode_RetriesAndThenCachesPositiveResultAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        int attempt = 0;
        (CacheClearingService service, CountingRustProcessHelper helper) = CreateService((_, _) =>
        {
            int exitCode = Interlocked.Increment(ref attempt) == 1 ? 137 : 0;
            return Task.FromResult(new ProcessExecutionResult { ExitCode = exitCode });
        });

        bool first = await service.IsRsyncAvailableAsync();
        bool second = await service.IsRsyncAvailableAsync();
        bool third = await service.IsRsyncAvailableAsync();

        Assert.False(first);
        Assert.True(second);
        Assert.True(third);
        Assert.Equal(2, helper.Starts);
    }

    [Theory]
    [InlineData(CacheDeleteMode.Full)]
    [InlineData(CacheDeleteMode.Rsync)]
    public void DeleteMode_SurvivesRestart(CacheDeleteMode mode)
    {
        (CacheClearingService first, _) = CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }));
        first.SetDeleteMode(mode);

        (CacheClearingService restarted, _) = CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }));

        Assert.Equal(mode, restarted.GetDeleteMode());
    }

    internal (CacheClearingService Service, CountingRustProcessHelper Helper) CreateService(
        Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>> handler)
    {
        string cachePath = Path.Combine(_root, "cache");
        string logPath = Path.Combine(_root, "logs");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logPath);

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logPath,
                ["LanCache:DataSources:0:Enabled"] = "true"
            })
            .Build();

        IPathResolver pathResolver = CacheScanGateHarness.CreateProxy<IPathResolver>((method, _) =>
            method.ReturnType == typeof(string) ? _root : null);

        StateService stateService = CreateStateService(_root);
        var datasourceService = new DatasourceService(
            configuration,
            pathResolver,
            NullLogger<DatasourceService>.Instance);
        var capabilityService = new DatasourceCapabilityService(datasourceService);
        var helper = new CountingRustProcessHelper(pathResolver, handler);

        var service = new CacheClearingService(
            NullLogger<CacheClearingService>.Instance,
            notifications: null!,
            configuration,
            pathResolver,
            stateService,
            helper,
            datasourceService,
            operationTracker: null!,
            capabilityService,
            operationStateService: null!,
            conflictChecker: null!);

        return (service, helper);
    }

    internal sealed class CountingRustProcessHelper : RustProcessHelper
    {
        private readonly Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>> _handler;

        public CountingRustProcessHelper(
            IPathResolver pathResolver,
            Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>> handler)
            : base(
                NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                pathResolver,
                operationTracker: null!)
        {
            _handler = handler;
        }

        public int Starts { get; private set; }

        public override Task<ProcessExecutionResult> ExecuteProcessAsync(
            ProcessStartInfo launch,
            CancellationToken cancellationToken)
        {
            Starts++;
            return _handler(launch, cancellationToken);
        }
    }
}
