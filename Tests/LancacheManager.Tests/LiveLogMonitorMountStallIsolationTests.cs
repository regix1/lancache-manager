using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that a stalled log mount on one datasource neither aborts startup seeding nor skips
/// live log ingestion for healthy sibling datasources on the same schedule tick.
/// </summary>
public sealed class LiveLogMonitorMountStallIsolationTests
{
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AlphaStalledAtStartup_BetaStillSeedsAtStartupAndAlphaSeedsWhenMountAnswersAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("a\n", 3)),
            CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.BetaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("b\n", 5)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            logsPath == fixture.AlphaLogPath
                ? new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 })
                : new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 }));

        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        try
        {
            // RunStartupAsync takes no token; WaitAsync bounds the test's wait
            await monitor.RunStartupAsync().WaitAsync(AnswerWindow, CancellationToken.None);
            Assert.Equal(5, fixture.State.GetLogSourcePositions("beta").GetValueOrDefault("access.log"));
            Assert.False(fixture.State.IsLogSeedPending("beta"));
            Assert.True(fixture.State.IsLogSeedPending("alpha"));
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        DateTime deadline = DateTime.UtcNow + AnswerWindow;
        while (fixture.State.IsLogSeedPending("alpha") && DateTime.UtcNow < deadline)
        {
            // RunAsync takes no token; WaitAsync bounds the test's wait
            await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow, CancellationToken.None));
            if (fixture.State.IsLogSeedPending("alpha"))
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }

        Assert.False(fixture.State.IsLogSeedPending("alpha"));
        Assert.Equal(3, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
    }

    [Fact]
    public async Task AlphaStalledOnTick_BetaStillIngestsNewLinesOnSameTickAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
        fixture.State.SetSetupCompleted(true);
        string alphaLog = Path.Combine(fixture.AlphaLogPath, "access.log");
        string betaLog = Path.Combine(fixture.BetaLogPath, "access.log");
        await File.WriteAllTextAsync(alphaLog, string.Concat(Enumerable.Repeat("a\n", 3)), CancellationToken.None);
        await File.WriteAllTextAsync(betaLog, string.Concat(Enumerable.Repeat("b\n", 5)), CancellationToken.None);
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            logsPath == fixture.AlphaLogPath
                ? new LogLineCountResult(3, 1, new Dictionary<string, long> { ["access.log"] = 3 })
                : new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 }));

        string script =
            "#!/bin/sh\n" +
            "printf '{\"schema_version\":1,\"terminal_status\":\"completed\",\"is_processing\":false,\"percent_complete\":100,\"status\":\"completed\",\"lines_parsed\":2,\"entries_saved\":0,\"total_lines\":7,\"source_positions\":{\"access.log\":7}}\\n' > \"$2\"\n";
        (LiveLogMonitorService monitor, MethodInfo startupMethod, MethodInfo tickMethod, ServiceProvider processorServices) =
            await CreateMonitorWithFakeProcessorAsync(fixture, script);
        using (processorServices)
        {
            // First start runs while both mounts answer so both datasources settle their seeds and initial sizes.
            await ((Task)startupMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
            Assert.Equal(5, fixture.State.GetLogSourcePositions("beta").GetValueOrDefault("access.log"));

            // Append over 10 KB to beta so the next tick crosses the size threshold and starts live ingest.
            await File.AppendAllTextAsync(betaLog, new string('x', 12_000) + "\n", CancellationToken.None);

            // Stall alpha on this tick and verify beta still ingests its new lines on that same tick.
            using var mountAnswers = new ManualResetEventSlim();
            Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
                fixture.Datasources.GetDatasource("alpha")!,
                mountAnswers);
            try
            {
                // ExecuteWorkAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
                await ((Task)tickMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
            }
            finally
            {
                mountAnswers.Set();
                slowListing.Join();
            }

            Assert.Equal(7, fixture.State.GetLogSourcePositions("beta").GetValueOrDefault("access.log"));
            Assert.Equal(3, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
        }
    }

    [Fact]
    public async Task AlphaStalledAtStartup_BetaAndAlphaEachStartAtTheirOwnLinesSinceAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: true);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("a\n", 6)),
            CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.BetaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("b\n", 5)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (logsPath, _) => Task.FromResult(
            logsPath == fixture.AlphaLogPath
                ? new LogLineCountResult(6, 1, new Dictionary<string, long> { ["access.log"] = 6 })
                {
                    SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 4 }
                }
                : new LogLineCountResult(5, 1, new Dictionary<string, long> { ["access.log"] = 5 })
                {
                    SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 2 }
                });

        var monitor = new StalledLogMountLiveMonitorTests.MonitorRuns(fixture);
        using var mountAnswers = new ManualResetEventSlim();
        Thread slowListing = StalledLogMountRouteTests.HoldRefreshLock(
            fixture.Datasources.GetDatasource("alpha")!,
            mountAnswers);
        try
        {
            // RunStartupAsync takes no token; WaitAsync bounds the test's wait
            await monitor.RunStartupAsync().WaitAsync(AnswerWindow, CancellationToken.None);
            Assert.Equal(3, fixture.State.GetLogSourcePositions("beta").GetValueOrDefault("access.log"));
            Assert.False(fixture.State.IsLogSeedPending("beta"));
            Assert.True(fixture.State.IsLogSeedPending("alpha"));
        }
        finally
        {
            mountAnswers.Set();
            slowListing.Join();
        }

        DateTime deadline = DateTime.UtcNow + AnswerWindow;
        while (fixture.State.IsLogSeedPending("alpha") && DateTime.UtcNow < deadline)
        {
            // RunAsync takes no token; WaitAsync bounds the test's wait
            await Record.ExceptionAsync(() => monitor.RunAsync().WaitAsync(AnswerWindow, CancellationToken.None));
            if (fixture.State.IsLogSeedPending("alpha"))
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }

        DateTime? storedMoment = fixture.State.GetSeedPendingSinceUtc();
        Assert.NotNull(storedMoment);
        Assert.Equal([storedMoment, storedMoment], fixture.RustHelper.CountSinceUtc);
        Assert.Equal(3, fixture.State.GetLogSourcePositions("beta").GetValueOrDefault("access.log"));
        Assert.Equal(2, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));
    }

    [Fact]
    public async Task SeededLinesSinceFirstStart_ImportOnNextTickWithoutNewWritesAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Concat(Enumerable.Repeat("a\n", 6)),
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(6, 1, new Dictionary<string, long> { ["access.log"] = 6 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 3 }
            });

        string recordDir = Path.GetDirectoryName(fixture.AlphaLogPath)!;
        string runsFile = Path.Combine(recordDir, "runs.txt");
        string positionsCopy = Path.Combine(recordDir, "positions.json");
        string script =
            "#!/bin/sh\n" +
            $"echo run >> '{runsFile}'\n" +
            $"cp \"$5\" '{positionsCopy}'\n" +
            "printf '{\"schema_version\":1,\"terminal_status\":\"completed\",\"is_processing\":false,\"percent_complete\":100,\"status\":\"completed\",\"lines_parsed\":3,\"entries_saved\":3,\"total_lines\":6,\"source_positions\":{\"access.log\":6}}\\n' > \"$2\"\n";

        (LiveLogMonitorService monitor, MethodInfo startupMethod, MethodInfo tickMethod, ServiceProvider processorServices) =
            await CreateMonitorWithFakeProcessorAsync(fixture, script);
        using (processorServices)
        {
            // OnStartupAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
            await ((Task)startupMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
            Assert.Equal(3, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));

            // ExecuteWorkAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
            await ((Task)tickMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
        }

        Assert.True(File.Exists(runsFile), "the importer should run on the next tick without new writes");
        Assert.Single(await File.ReadAllLinesAsync(runsFile, CancellationToken.None));
        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(positionsCopy, CancellationToken.None));
        Assert.Equal(3, doc.RootElement.GetProperty("sources").GetProperty("access.log").GetInt64());
    }

    [Fact]
    public async Task SeededLinesAfterRotationWithEmptyCurrentLog_ImportOnNextTickAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture(includeBeta: false);
        fixture.State.SetSetupCompleted(true);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log.1"),
            string.Concat(Enumerable.Repeat("a\n", 6)),
            CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(fixture.AlphaLogPath, "access.log"),
            string.Empty,
            CancellationToken.None);
        fixture.RustHelper.CountHandler = (_, _) => Task.FromResult(
            new LogLineCountResult(6, 2, new Dictionary<string, long> { ["access.log"] = 6 })
            {
                SourceLinesSince = new Dictionary<string, long> { ["access.log"] = 3 }
            });

        string recordDir = Path.GetDirectoryName(fixture.AlphaLogPath)!;
        string runsFile = Path.Combine(recordDir, "runs.txt");
        string positionsCopy = Path.Combine(recordDir, "positions.json");
        string script =
            "#!/bin/sh\n" +
            $"echo run >> '{runsFile}'\n" +
            $"cp \"$5\" '{positionsCopy}'\n" +
            "printf '{\"schema_version\":1,\"terminal_status\":\"completed\",\"is_processing\":false,\"percent_complete\":100,\"status\":\"completed\",\"lines_parsed\":3,\"entries_saved\":3,\"total_lines\":6,\"source_positions\":{\"access.log\":6}}\\n' > \"$2\"\n";

        (LiveLogMonitorService monitor, MethodInfo startupMethod, MethodInfo tickMethod, ServiceProvider processorServices) =
            await CreateMonitorWithFakeProcessorAsync(fixture, script);
        using (processorServices)
        {
            // OnStartupAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
            await ((Task)startupMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
            Assert.Equal(3, fixture.State.GetLogSourcePositions("alpha").GetValueOrDefault("access.log"));

            // ExecuteWorkAsync gets CancellationToken.None (a test has no token); WaitAsync bounds the test's wait
            await ((Task)tickMethod.Invoke(monitor, [CancellationToken.None])!).WaitAsync(AnswerWindow, CancellationToken.None);
        }

        Assert.True(File.Exists(runsFile), "the importer should run even when rotation left access.log at 0 bytes");
        Assert.Single(await File.ReadAllLinesAsync(runsFile, CancellationToken.None));
        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(positionsCopy, CancellationToken.None));
        Assert.Equal(3, doc.RootElement.GetProperty("sources").GetProperty("access.log").GetInt64());
    }

    [SupportedOSPlatform("linux")]
    [LinuxFact]
    public async Task CountLogLinesAsync_SendsSinceOptionAndReadsSourceLinesSinceAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string argsFile = Path.Combine(root, "args.txt");
            string child = Path.Combine(root, nameof(IPathResolver.GetRustLogManagerPath));
            UnreadLogCountAnswerTests.WriteChild(
                child,
                $"printf '%s\\n' \"$@\" > '{argsFile}'\n" +
                "printf '%s\\n' '" + LogsControllerRustFileOperationsTests.CompletedEvent(
                    "\"linesProcessed\":6,\"filesProcessed\":1,\"bytesDeleted\":0,\"sourceLineCounts\":{\"access.log\":6},"
                    + "\"fileLineCounts\":{\"access.log\":6},\"sourceLinesSince\":{\"access.log\":3}") + "'\n");
            IPathResolver pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = root;
            using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var helper = new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                processManager,
                pathResolver,
                operationTracker: null!)
            {
                OomGroupPath = Path.Combine(root, "memory.oom.group")
            };
            DateTime moment = new DateTime(2026, 12, 21, 22, 2, 45, 123, DateTimeKind.Utc).AddTicks(4567);

            LogLineCountResult result = await helper.CountLogLinesAsync(
                Path.Combine(root, "logs"),
                sinceUtc: moment,
                cancellationToken: CancellationToken.None);

            string[] args = await File.ReadAllLinesAsync(argsFile, CancellationToken.None);
            int sinceIndex = Array.IndexOf(args, "--since");
            Assert.True(sinceIndex >= 0 && sinceIndex + 1 < args.Length);
            Assert.Equal("2026-12-21T22:02:45.1234567Z", args[sinceIndex + 1]);
            Assert.Equal(3, result.SourceLinesSince["access.log"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(
        LiveLogMonitorService Monitor,
        MethodInfo StartupMethod,
        MethodInfo TickMethod,
        ServiceProvider ProcessorServices)> CreateMonitorWithFakeProcessorAsync(
        LogsControllerRustFileOperationsTests.ControllerFixture fixture,
        string scriptBody)
    {
        string fakeProcessorPath = fixture.PathResolver.GetRustLogProcessorPath();
        Directory.CreateDirectory(Path.GetDirectoryName(fakeProcessorPath)!);
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(fakeProcessorPath, scriptBody, CancellationToken.None);
        }
        else
        {
            ExecutableFile.Write(fakeProcessorPath, scriptBody);
        }

        ISignalRNotificationService notifications = (ISignalRNotificationService)(object)fixture.Notifications;
        RustLogProcessorService? processor = null;
        ServiceProvider processorServices = new ServiceCollection()
            .AddSingleton(fixture.RepairOwner)
            .AddSingleton(_ => processor!)
            .AddSingleton(new PrefillSessionService(contextFactory: null!, NullLogger<PrefillSessionService>.Instance))
            .BuildServiceProvider();
        var processorRustHelper = new RustProcessHelper(
            NullLogger<RustProcessHelper>.Instance,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            fixture.PathResolver,
            fixture.Tracker);
        processor = new RustLogProcessorService(
            NullLogger<RustLogProcessorService>.Instance,
            fixture.PathResolver,
            notifications,
            fixture.State,
            processorServices,
            processorRustHelper,
            fixture.Datasources,
            fixture.Tracker,
            TimeProvider.System);
        var monitor = new LiveLogMonitorService(
            NullLogger<LiveLogMonitorService>.Instance,
            new ConfigurationBuilder().Build(),
            processor,
            fixture.State,
            fixture.Datasources,
            fixture.Checker,
            fixture.RustHelper,
            fixture.RepairOwner,
            notifications);

        MethodInfo startupMethod = typeof(LiveLogMonitorService).GetMethod("OnStartupAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo tickMethod = typeof(LiveLogMonitorService).GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (monitor, startupMethod, tickMethod, processorServices);
    }
}
