using System.Reflection;
using System.Threading.Channels;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// Reads of the log mount outside the Logs page routes: the permission monitor's run, the nginx reopen advice
/// the config route shows, the start of a corruption scan, and the log position reset. On a stalled mount each
/// must end with the mount's own reason within the time a route keeps, and leave nothing half done, instead of
/// waiting as long as the mount does.
/// </summary>
public sealed class StalledLogMountBackgroundReadsTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private const string MountNotAnswering = "errors.logs.mountNotAnswering";

    /// <summary>
    /// Two datasources; the first loses write access to its cache while the second's logs folder stops answering
    /// at the run's own check of it. The run must end with the mount's reason, and once the mount answers, the
    /// next run must still send the stall-end event and keep the stored change.
    /// </summary>
    [Fact]
    public async Task APermissionRunOnAStalledLogMountEndsAndTheNextRunStillSendsTheChangeAsync()
    {
        using (var startScene = new MountScene("alpha", "beta"))
        {
            startScene.State.SetSetupCompleted(true);
            var starting = new MonitorRuns(startScene, DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>());
            startScene.StallLogsWriteCheck("beta", 1);
            var startup = Task.Run(starting.RunStartupAsync);
            try
            {
                await Task.WhenAny(startup, Task.Delay(AnswerWindow));
                Assert.True(
                    EndedWithMountReason(startup),
                    $"with the logs folder stalled at the startup write check, the monitor's startup run {Outcome(startup)}");
            }
            finally
            {
                startScene.MountAnswers();
                await Task.WhenAny(startup, Task.Delay(AnswerWindow));
            }
        }

        var stallPoints = new (int Read, string Where)[]
        {
            (1, "at the run's write check of the logs folder")
        };
        foreach (var (read, where) in stallPoints)
        {
            using var scene = new MountScene("alpha", "beta");
            var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>();
            var monitor = new MonitorRuns(scene, notifications);
            var recorded = (RecordingNotifications)(object)notifications;
            int PermissionChangesSince(int from) => recorded.Events
                .Skip(from)
                .Count(sentEvent => sentEvent.EventName == SignalREvents.DirectoryPermissionsChanged);
            await monitor.RunAsync();
            Assert.True(
                PermissionChangesSince(0) == 1,
                $"the first run, which learns both datasources, sent {PermissionChangesSince(0)} permission changes where one is due");

            var sentBefore = recorded.Events.Count;
            scene.LoseCacheWriteAccess("alpha");
            scene.StallLogsWriteCheck("beta", read);
            var stalledRun = Task.Run(monitor.RunAsync);
            Task? nextRun = null;
            try
            {
                await Task.WhenAny(stalledRun, Task.Delay(AnswerWindow));
                Assert.True(
                    EndedWithMountReason(stalledRun),
                    $"with the logs folder stalled {where}, the permission run {Outcome(stalledRun)}, so the"
                    + " monitor shows running for as long as the mount stays stalled");
                // The healthy datasource's change is stored and sent immediately while the stalled datasource's
                // flags stay untouched until its mount answers.
                int sentByStalledRun = PermissionChangesSince(sentBefore);
                Assert.True(
                    sentByStalledRun == 1 && !scene.Datasources.IsCacheWritable("alpha") && scene.Datasources.IsLogsWritable("beta"),
                    $"with the logs folder stalled {where}, the permission run sent {sentByStalledRun} permission"
                    + $" changes, stored alpha's lost cache write access: {!scene.Datasources.IsCacheWritable("alpha")},"
                    + $" and kept beta's logs writable: {scene.Datasources.IsLogsWritable("beta")}");

                scene.MountAnswers();
                // The mount refuses a path at once while its timed-out read still runs, so the next run starts
                // only once that read has returned, as the monitor's next tick 30 s later would find it.
                await scene.UnansweredReadsEndAsync().WaitAsync(AnswerWindow);
                nextRun = Task.Run(monitor.RunAsync);
                await Task.WhenAny(nextRun, Task.Delay(AnswerWindow));
                int sent = PermissionChangesSince(sentBefore);
                Assert.True(
                    nextRun.IsCompletedSuccessfully && sent == 2 && !scene.Datasources.IsCacheWritable("alpha"),
                    $"with the logs folder stalled {where}, the run after the mount answered {Outcome(nextRun)},"
                    + $" sent {sent} permission changes where two are due (one from the stalled run and one for the stall's end),"
                    + $" and stored the lost cache write access: {!scene.Datasources.IsCacheWritable("alpha")},"
                    + " so the page keeps showing stale state");
            }
            finally
            {
                scene.MountAnswers();
                await Task.WhenAny(Task.WhenAll(stalledRun, nextRun ?? Task.CompletedTask), Task.Delay(AnswerWindow));
            }
        }
    }

    /// <summary>
    /// The nginx reopen advice of a datasource lists its log files. With the listing stuck on the mount it must
    /// end with the mount's reason, so the config route answers that reason instead of waiting.
    /// </summary>
    [Fact]
    public async Task TheReopenAdviceOnAStalledLogMountEndsWithTheMountReasonAsync()
    {
        using var scene = new MountScene("alpha");
        var nginx = new NginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            scene.Configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            scene.Paths);
        scene.HoldListing("alpha");
        var advice = Task.Run(() => nginx.GetNginxReopenAvailabilityAsync(scene.Datasource("alpha")));
        try
        {
            await Task.WhenAny(advice, Task.Delay(AnswerWindow));
            Assert.True(
                EndedWithMountReason(advice),
                $"the nginx reopen advice {Outcome(advice)}, so the config page waits as long as the mount does");
        }
        finally
        {
            scene.MountAnswers();
            await Task.WhenAny(advice, Task.Delay(AnswerWindow));
        }
    }

    /// <summary>
    /// A corruption scan first checks the key scheme of every datasource, which lists the log files. With the
    /// listing stuck on the mount the start must end with the mount's reason.
    /// </summary>
    [Fact]
    public async Task ACorruptionScanStartOnAStalledLogMountEndsWithTheMountReasonAsync()
    {
        using var scene = new MountScene("alpha");
        var scans = new CorruptionDetectionService(
            NullLogger<CorruptionDetectionService>.Instance,
            scene.Configuration,
            scene.Paths,
            rustProcessHelper: null!,
            notifications: null!,
            scene.Datasources,
            dbContextFactory: null!,
            operationStateService: null!,
            operationTracker: null!,
            new DatasourceCapabilityService(scene.Datasources),
            Idle(),
            nginxLogRotationService: null!,
            scene.State,
            conflictChecker: null!);
        scene.HoldListing("alpha");
        var start = Task.Run(() => scans.StartDetectionAsync());
        try
        {
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
            Assert.True(
                EndedWithMountReason(start),
                $"the corruption scan start {Outcome(start)}, so the scan card waits as long as the mount does");
        }
        finally
        {
            scene.MountAnswers();
            await Task.WhenAny(start, Task.Delay(AnswerWindow));
        }
    }

    /// <summary>
    /// A log position reset lists each datasource's log files. With the listing stuck on the mount, the reset of
    /// one datasource and the reset of every datasource (the second one stuck) must end with the mount's reason and
    /// leave every resume record and stored position as it was.
    /// </summary>
    [Fact]
    public async Task ALogPositionResetOnAStalledLogMountEndsAndChangesNothingAsync()
    {
        const long StoredPosition = 500;
        var resets = new (string Stuck, string What, Func<RustLogProcessorService, Task> Send)[]
        {
            ("alpha", "the reset of one datasource", processor => Task.Run(() => processor.ResetLogPosition("alpha"))),
            ("beta", "the reset of every datasource", processor => Task.Run(() => processor.ResetLogPosition()))
        };
        foreach (var (stuck, what, send) in resets)
        {
            using var scene = new MountScene("alpha", "beta");
            var processor = scene.LogProcessor();
            foreach (var name in scene.Names)
            {
                File.WriteAllText(RustLogProcessorService.ResumePath(scene.Paths, name), "{}");
                scene.State.SetLogPosition(name, StoredPosition);
                scene.State.SetLogSourcePositions(name, new Dictionary<string, long> { ["access.log"] = StoredPosition });
            }

            scene.HoldListing(stuck);
            var reset = send(processor);
            try
            {
                await Task.WhenAny(reset, Task.Delay(AnswerWindow));
                var problems = new List<string>();
                if (!EndedWithMountReason(reset))
                {
                    problems.Add($"{what} {Outcome(reset)}");
                }

                foreach (var name in scene.Names)
                {
                    if (!File.Exists(RustLogProcessorService.ResumePath(scene.Paths, name)))
                    {
                        problems.Add($"{what} deleted the resume record of '{name}' while the mount was stalled");
                    }

                    if (scene.State.GetLogPosition(name) != StoredPosition)
                    {
                        problems.Add($"{what} moved the stored position of '{name}' while the mount was stalled");
                    }

                    if (scene.State.GetLogSourcePositions(name).GetValueOrDefault("access.log") != StoredPosition)
                    {
                        problems.Add($"{what} moved the stored position of '{name}' access.log while the mount was stalled");
                    }
                }

                Assert.True(problems.Count == 0, string.Join("\n", problems));
            }
            finally
            {
                scene.MountAnswers();
                await Task.WhenAny(reset, Task.Delay(AnswerWindow));
            }
        }
    }

    private static bool EndedWithMountReason(Task task) =>
        task.IsFaulted && task.Exception!.InnerException is ServiceUnavailableException { StageKey: MountNotAnswering };

    private static string Outcome(Task task) => task.Status switch
    {
        TaskStatus.RanToCompletion => "ended without the mount's reason",
        TaskStatus.Faulted => $"ended with {task.Exception!.InnerException!.GetType().Name} instead of the mount's reason",
        TaskStatus.Canceled => "was canceled instead of ending with the mount's reason",
        _ => $"was still waiting on the stalled log mount {AnswerWindow.TotalSeconds:0} s later"
    };

    /// <summary>Runs the monitor's scheduled work once, the way each tick of its schedule does.</summary>
    internal sealed class MonitorRuns(
        IConfiguration configuration,
        IPathResolver paths,
        DatasourceService datasources,
        ISignalRNotificationService notifications,
        IStateService state)
        : DirectoryPermissionMonitorService(
            NullLogger<DirectoryPermissionMonitorService>.Instance,
            configuration,
            paths,
            datasources,
            notifications,
            state)
    {
        public MonitorRuns(MountScene scene, ISignalRNotificationService notifications)
            : this(scene.Configuration, scene.Paths, scene.Datasources, notifications, scene.State)
        {
        }

        public Task RunAsync() => ExecuteWorkAsync(CancellationToken.None);

        public Task RunStartupAsync() => OnStartupAsync(CancellationToken.None);
    }

    /// <summary>
    /// Datasources with their own cache and logs folders under one temporary root. The logs folder of a datasource
    /// stalls in two ways: its listing is stuck on the mount, or one numbered write check of it never answers.
    /// Either holds until <see cref="MountAnswers"/>.
    /// </summary>
    internal sealed class MountScene : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"lm-stalled-background-{Guid.NewGuid():N}");
        private readonly ManualResetEventSlim _mountAnswers = new();
        private readonly List<Thread> _stuckListings = [];
        private readonly HashSet<string> _cacheWriteLost = new(StringComparer.Ordinal);
        private string? _stalledLogs;
        private int _stalledRead;
        private bool _stallsEveryLaterRead;
        private int _logsReads;
        private int _waitingReads;
        private readonly TaskCompletionSource _cacheAnswerRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _cacheAnswerReleased = new();
        private string? _heldCacheAnswer;
        private string? _heldWriteChecks;
        private readonly Channel<TaskCompletionSource<bool>> _waitingWriteChecks = Channel.CreateUnbounded<TaskCompletionSource<bool>>();
        private readonly List<TaskCompletionSource<bool>> _unansweredWriteChecks = [];

        public MountScene(params string[] names)
        {
            Names = names;
            var settings = new Dictionary<string, string?> { ["NginxLogRotation:Enabled"] = "false" };
            for (var index = 0; index < names.Length; index++)
            {
                var logs = LogsPath(names[index]);
                Directory.CreateDirectory(logs);
                Directory.CreateDirectory(CachePath(names[index]));
                File.WriteAllText(Path.Combine(logs, "access.log"), "line\n");
                settings[$"LanCache:DataSources:{index}:Name"] = names[index];
                settings[$"LanCache:DataSources:{index}:CachePath"] = CachePath(names[index]);
                settings[$"LanCache:DataSources:{index}:LogPath"] = logs;
                settings[$"LanCache:DataSources:{index}:Enabled"] = "true";
            }

            Directory.CreateDirectory(Path.Combine(_root, nameof(IPathResolver.GetOperationsDirectory)));
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)folders).Root = _root;
            Paths = CreateProxy<IPathResolver>((method, args) =>
            {
                if (method.Name == nameof(IPathResolver.IsDirectoryWritable) && args?[0] is string folder)
                {
                    if (_heldWriteChecks is { } heldFolder && folder.StartsWith(heldFolder, StringComparison.Ordinal))
                    {
                        var check = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (_unansweredWriteChecks)
                        {
                            _unansweredWriteChecks.Add(check);
                        }

                        _waitingWriteChecks.Writer.TryWrite(check);
                        return check.Task.GetAwaiter().GetResult();
                    }

                    if (_heldCacheAnswer is { } held
                        && folder.StartsWith(CachePath(held), StringComparison.Ordinal)
                        && Interlocked.CompareExchange(ref _heldCacheAnswer, null, held) == held)
                    {
                        bool writable = !_cacheWriteLost.Contains(held) && (bool)method.Invoke(folders, args)!;
                        _cacheAnswerRead.TrySetResult();
                        _cacheAnswerReleased.Wait();
                        return writable;
                    }

                    if (_cacheWriteLost.Any(name => folder.StartsWith(CachePath(name), StringComparison.Ordinal)))
                    {
                        return false;
                    }

                    if (_stalledLogs is { } stalled
                        && folder.StartsWith(LogsPath(stalled), StringComparison.Ordinal)
                        && Interlocked.Increment(ref _logsReads) is var logsRead
                        && (logsRead == _stalledRead || (_stallsEveryLaterRead && logsRead > _stalledRead)))
                    {
                        Interlocked.Increment(ref _waitingReads);
                        _mountAnswers.Wait();
                        Interlocked.Decrement(ref _waitingReads);
                    }
                }

                return method.Invoke(folders, args);
            });
            Datasources = new DatasourceService(Configuration, Paths, NullLogger<DatasourceService>.Instance);
            State = StateTestMethods.CreateStateService(_root);
        }

        public IReadOnlyList<string> Names { get; }

        public IConfiguration Configuration { get; }

        public IPathResolver Paths { get; }

        public DatasourceService Datasources { get; }

        public StateService State { get; }

        public ResolvedDatasource Datasource(string name) => Datasources.GetDatasource(name)!;

        public void LoseCacheWriteAccess(string name) => _cacheWriteLost.Add(name);

        public void RegainCacheWriteAccess(string name) => _cacheWriteLost.Remove(name);

        /// <summary>
        /// The next write check of the cache folder of <paramref name="name"/> reads the folder, then keeps its answer
        /// until <see cref="ReleaseCacheAnswer"/> or <see cref="MountAnswers"/>. <see cref="CacheAnswerRead"/> ends once
        /// that check has read the folder.
        /// </summary>
        public void HoldNextCacheAnswer(string name) => _heldCacheAnswer = name;

        public Task CacheAnswerRead => _cacheAnswerRead.Task;

        public void ReleaseCacheAnswer() => _cacheAnswerReleased.Set();

        /// <summary>
        /// Every write check of <paramref name="folder"/> from now waits before it reads the folder. Each one arrives on
        /// <see cref="WaitingWriteChecks"/> in the order it started and reads the folder as writable or not when the test
        /// sets its answer; <see cref="MountAnswers"/> answers every one still waiting as writable.
        /// </summary>
        public void HoldWriteChecks(string folder) => _heldWriteChecks = folder;

        public ChannelReader<TaskCompletionSource<bool>> WaitingWriteChecks => _waitingWriteChecks.Reader;

        /// <summary>
        /// The <paramref name="read"/>th write check of the logs folder of <paramref name="name"/> from now never answers,
        /// and with <paramref name="andEveryLater"/> neither does any check after it.
        /// </summary>
        public void StallLogsWriteCheck(string name, int read, bool andEveryLater = false)
        {
            _logsReads = 0;
            _stalledRead = read;
            _stallsEveryLaterRead = andEveryLater;
            _stalledLogs = name;
        }

        /// <summary>The write checks of the logs folder still blocked on the stalled mount, each holding its thread.</summary>
        public int WaitingReads => Volatile.Read(ref _waitingReads);

        public void HoldListing(string name) =>
            _stuckListings.Add(StalledLogMountRouteTests.HoldRefreshLock(Datasource(name), _mountAnswers));

        public void MountAnswers()
        {
            _mountAnswers.Set();
            _cacheAnswerReleased.Set();
            lock (_unansweredWriteChecks)
            {
                _unansweredWriteChecks.ForEach(check => check.TrySetResult(true));
            }

            foreach (var listing in _stuckListings)
            {
                listing.Join();
            }
        }

        private static (Dictionary<string, Dictionary<Task, long>> Records, object Gate) UnansweredState() =>
            (
                (Dictionary<string, Dictionary<Task, long>>)typeof(LogMount)
                    .GetField("_unanswered", BindingFlags.NonPublic | BindingFlags.Static)!
                    .GetValue(null)!,
                typeof(LogMount)
                    .GetField("_unansweredLock", BindingFlags.NonPublic | BindingFlags.Static)!
                    .GetValue(null)!
            );

        /// <summary>
        /// Reports whether <see cref="LogMount"/> currently records an active unanswered read under <paramref name="path"/>.
        /// </summary>
        internal static bool IsUnanswered(string path)
        {
            (Dictionary<string, Dictionary<Task, long>> unanswered, object unansweredLock) = UnansweredState();
            lock (unansweredLock)
            {
                return unanswered.ContainsKey(path);
            }
        }

        /// <summary>
        /// Ends once every read of this scene's folders that <see cref="LogMount"/> recorded as unanswered has
        /// returned and its record is gone, so a later ask of that path reads again instead of failing at once.
        /// </summary>
        public Task UnansweredReadsEndAsync() => UnansweredReadsEndAsync(_root);

        /// <summary>
        /// Ends once every read under <paramref name="root"/> that <see cref="LogMount"/> recorded as unanswered
        /// has returned and its record is gone, so a later ask of that path reads again instead of failing at once.
        /// </summary>
        public static Task UnansweredReadsEndAsync(string root)
        {
            (Dictionary<string, Dictionary<Task, long>> unanswered, object unansweredLock) = UnansweredState();
            List<Task> reads;
            lock (unansweredLock)
            {
                reads = unanswered
                    .Where(record => record.Key.StartsWith(root, StringComparison.Ordinal))
                    .SelectMany(record => record.Value.Keys)
                    .ToList();
            }
            // The mount drops a record in a synchronous continuation it adds right after recording the read.
            // Synchronous continuations run in the order they were added, so one added here runs after that drop.
            return Task.WhenAll(reads
                .Select(read => read.ContinueWith(
                    _ => { },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default)));
        }

        public RustLogProcessorService LogProcessor()
        {
            var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var tracker = new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
            return new RustLogProcessorService(
                NullLogger<RustLogProcessorService>.Instance,
                Paths,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                State,
                new ServiceCollection().BuildServiceProvider(),
                new RustProcessHelper(NullLogger<RustProcessHelper>.Instance, processManager, Paths, tracker),
                Datasources,
                tracker,
                TimeProvider.System);
        }

        public void Dispose()
        {
            MountAnswers();
            _mountAnswers.Dispose();
            _cacheAnswerReleased.Dispose();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        private string LogsPath(string name) => Path.Combine(_root, $"{name}-logs");

        private string CachePath(string name) => Path.Combine(_root, $"{name}-cache");
    }
}
