using System.Diagnostics;
using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that <see cref="CacheClearingService.IsRsyncAvailableAsync"/> caches a positive result once
/// <c>which rsync</c> exits 0 and retries after a non-zero exit code or spawn exception, and that the
/// delete mode in use is always the stored one, with one mode for a whole clear.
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

    /// <summary>One copy of the mode exists, so saves that overlap cannot leave a clear using another mode than the stored one.</summary>
    [Fact]
    public void DeleteModeInUse_IsTheStoredOne()
    {
        StateService state = CreateStateService(_root);
        (CacheClearingService service, _) = CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }), state);

        service.SetDeleteMode(CacheDeleteMode.Full);
        state.SetCacheDeleteMode(CacheDeleteMode.Rsync);

        Assert.Equal(CacheDeleteMode.Rsync, service.GetDeleteMode());
    }

    [Fact]
    public void DeleteModeWhoseSaveFails_LeavesTheModeInUseAsItWas()
    {
        OperationRepairTests.FailingStateService state = OperationRepairTests.CreateFailingStateService(_root);
        (CacheClearingService service, _) = CreateService((_, _) =>
            Task.FromResult(new ProcessExecutionResult { ExitCode = 0 }), state);
        service.SetDeleteMode(CacheDeleteMode.Full);

        state.FailStateWrites = true;
        Assert.Throws<ServiceUnavailableException>(() => service.SetDeleteMode(CacheDeleteMode.Rsync));

        Assert.Equal(CacheDeleteMode.Full, service.GetDeleteMode());
        Assert.Equal(CacheDeleteMode.Full, state.GetCacheDeleteMode());
    }

    [Fact]
    public async Task DeleteModeChangedDuringAClear_LeavesEveryDatasourceAndTheSpeedOnTheFirstModeAsync()
    {
        await using CacheScanDetectionPhaseTests.RepairRun run = await CacheScanDetectionPhaseTests.RepairRun.CreateAsync(
            ("alpha", ["access.log"], true),
            ("beta", ["access.log"], true));
        CacheClearingService clearing = run.Clearing;
        List<string> modes = [];
        IPathResolver paths = CacheScanGateHarness.CreateProxy<IPathResolver>((method, _) =>
            method.ReturnType == typeof(string) ? run.Root : null);
        CacheScanGateHarness.SetField(clearing, "_rustProcessHelper", new CountingRustProcessHelper(paths, async (launch, cancellationToken) =>
        {
            Match arguments = Regex.Match(launch.Arguments, "^\"[^\"]*\" \"(?<progress>[^\"]*)\" (?<mode>\\w+) ");
            modes.Add(arguments.Groups["mode"].Value);
            await File.WriteAllTextAsync(
                arguments.Groups["progress"].Value,
                """{"isProcessing":false,"status":"completed","directoriesProcessed":1,"totalDirectories":1,"bytesDeleted":1,"filesDeleted":1}""",
                cancellationToken);
            clearing.SetDeleteMode(CacheDeleteMode.Rsync);
            return new ProcessExecutionResult { ExitCode = 0 };
        }));
        clearing.SetDeleteMode(CacheDeleteMode.Full);

        Guid clearId = Assert.IsType<Guid>(await clearing.StartCacheClearAsync());

        Assert.Equal(
            OperationStatus.Completed,
            (await CacheScanDetectionPhaseTests.WaitForTerminalAsync(run.Tracker, clearId)).Status);
        Assert.Equal(["full", "full"], modes);
        Assert.Equal(2, run.State.GetCacheClearRate(CacheDeleteMode.Full)?.FilesDeleted);
        Assert.Null(run.State.GetCacheClearRate(CacheDeleteMode.Rsync));
        Assert.Equal(CacheDeleteMode.Rsync, clearing.GetDeleteMode());
    }

    internal (CacheClearingService Service, CountingRustProcessHelper Helper) CreateService(
        Func<ProcessStartInfo, CancellationToken, Task<ProcessExecutionResult>> handler,
        StateService? state = null)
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

        StateService stateService = state ?? CreateStateService(_root);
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

        public override Task<ProcessExecutionResult> ExecuteTrackedProcessWithProgressEventsAsync(
            ProcessStartInfo start,
            Guid? operationId,
            Func<RustProgressEvent, Task>? onProgressEvent,
            string processLabel = "rust",
            CancellationToken cancellationToken = default)
            => ExecuteProcessAsync(start, cancellationToken);
    }
}
