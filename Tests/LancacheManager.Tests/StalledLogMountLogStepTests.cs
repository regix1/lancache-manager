using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.CacheScanGateHarness;

namespace LancacheManager.Tests;

/// <summary>
/// A log removal, a log purge and a corruption log step each list the datasource's log files before the child
/// starts, while the step holds the log files. On a stalled log mount the person's Cancel must still end the step,
/// and another log step must then get the log files, instead of both waiting as long as the mount does.
/// </summary>
public sealed class StalledLogMountLogStepTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    /// <summary>Every log step that lists the log files before its child, by the file that runs it.</summary>
    private static readonly LogStep[] Steps =
    [
        new("RustLogRemovalService.cs", "a log removal step", ReachedLogStep, scene => scene.Removal().ResumeRepairAsync(
            new OperationRepair
            {
                Id = scene.OperationId,
                Type = OperationType.LogRemoval,
                Name = "Log Removal",
                StartedAt = DateTime.UtcNow,
                LogRemoval = new LogRemovalRepair { Service = "steam", Datasource = "alpha" },
                Sources = [new OperationRepairSource { Datasource = "alpha", LogRewriteStarted = true }]
            },
            scene.Stop.Token)),
        new("LogPurgeRunner.cs", "a log purge", scene => scene.PurgeListing.Task, scene => scene.Purge().RunAsync(
            scene.OperationId,
            scene.Alpha,
            new LogPurgeTargets(["http://steam/depot/1/chunk/a"], [], "steam"),
            keepUnreadLines: true,
            onProgress: null,
            scene.Stop.Token)),
        new("CorruptionDetectionService.cs", "a corruption log step", ReachedLogStep, scene => scene.Corruption().RunCorruptionLogStepAsync(
            scene.OperationId,
            scene.Alpha,
            "steam",
            Path.Combine(scene.Fixture.OperationsPath, "evidence.json"),
            "monolithic",
            onProgress: null,
            scene.Stop.Token))
    ];

    /// <summary>Read the log files list through a log mount limit of their own, and are checked elsewhere.</summary>
    private static readonly string[] BoundedListers = ["NginxLogRotationService.cs", "LogsController.cs"];

    [Fact]
    public async Task ACanceledLogStepOnAStalledLogMountEndsAndFreesTheLogFilesAsync()
    {
        var source = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager");
        var listers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadLines(file).Any(line =>
                line.Contains($"{nameof(NginxLogRotationService.GetAffectedLogPaths)}(", StringComparison.Ordinal)
                && !line.Contains("public static", StringComparison.Ordinal)))
            .Select(file => Path.GetFileName(file)!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(listers.Count > 0, "no file that lists the log files was found, so this check reads nothing");
        var unlisted = listers
            .Except(Steps.Select(step => step.File))
            .Except(BoundedListers)
            .ToList();
        Assert.True(
            unlisted.Count == 0,
            "these files list the log files but no step of theirs is sent here:\n" + string.Join("\n", unlisted));

        var problems = new List<string>();
        foreach (var step in Steps)
        {
            using var scene = new StepScene();
            var run = Task.Run(() => step.Run(scene));
            Task? next = null;
            try
            {
                // Canceled once the step is past its last cancel check before the listing, the moment a person's
                // click reaches a step that waits on the mount.
                await step.Reached(scene).WaitAsync(AnswerWindow);
                scene.Stop.Cancel();
                var ended = await Task.WhenAny(run, Task.Delay(AnswerWindow)) == run;
                if (!ended)
                {
                    problems.Add($"{step.What} was still waiting on the stalled log mount 15 s after the person canceled it");
                }

                next = Task.Run(async () =>
                {
                    await using var held = await scene.Fixture.RepairOwner.LockLogFilesAsync(
                        Guid.NewGuid(),
                        OperationType.LogRemoval,
                        LogFileLockKind.Rewrite,
                        CancellationToken.None);
                });
                if (await Task.WhenAny(next, Task.Delay(AnswerWindow)) != next)
                {
                    problems.Add($"another log step still waited for the log files 15 s after {step.What} was canceled on the stalled log mount");
                }
            }
            finally
            {
                scene.MountAnswers();
                await Task.WhenAny(Task.WhenAll(run, next ?? Task.CompletedTask), Task.Delay(TimeSpan.FromSeconds(30)));
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static Task ReachedLogStep(StepScene scene) =>
        scene.Fixture.RepairOwner.WaitForLogStepAsync(active: true, CancellationToken.None);

    private sealed record LogStep(string File, string What, Func<StepScene, Task> Reached, Func<StepScene, Task> Run);

    /// <summary>
    /// The two datasources of <see cref="LogsControllerRustFileOperationsTests.ControllerFixture"/>, with a listing of
    /// alpha stuck on the mount until <see cref="MountAnswers"/>. The purge's second ask for the operations folder is
    /// its resume record, the last thing it does before its listing.
    /// </summary>
    private sealed class StepScene : IDisposable
    {
        private readonly ManualResetEventSlim _mountAnswers = new();
        private readonly Thread _stuckListing;
        private readonly IConfiguration _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NginxLogRotation:Enabled"] = "false" })
            .Build();
        private readonly IPathResolver _paths;
        private readonly NginxLogRotationService _nginx;
        private int _operationsAsks;

        public StepScene()
        {
            var folders = System.Reflection.DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)folders).Root = Path.GetDirectoryName(Fixture.OperationsPath)!;
            _paths = CreateProxy<IPathResolver>((method, args) =>
            {
                if (method.Name == nameof(IPathResolver.GetOperationsDirectory)
                    && Interlocked.Increment(ref _operationsAsks) == 2)
                {
                    PurgeListing.TrySetResult();
                }

                return method.Invoke(folders, args);
            });
            _nginx = new NginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                _configuration,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                _paths);
            _stuckListing = StalledLogMountRouteTests.HoldRefreshLock(Alpha, _mountAnswers);
        }

        public LogsControllerRustFileOperationsTests.ControllerFixture Fixture { get; } = new();

        public ResolvedDatasource Alpha => Fixture.Datasources.GetDatasource("alpha")!;

        public Guid OperationId { get; } = Guid.NewGuid();

        public CancellationTokenSource Stop { get; } = new();

        public TaskCompletionSource PurgeListing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RustLogRemovalService Removal() => new(
            NullLogger<RustLogRemovalService>.Instance,
            _paths,
            notifications: null!,
            cacheManagementService: null!,
            Fixture.RustHelper,
            _nginx,
            dbContextFactory: null!,
            Fixture.Datasources,
            Fixture.Tracker,
            Fixture.State,
            Fixture.RepairOwner,
            Fixture.Checker);

        public LogPurgeRunner Purge() => new(
            _paths,
            Fixture.RustHelper,
            _nginx,
            Fixture.State,
            Fixture.RepairOwner,
            NullLogger.Instance);

        public CorruptionDetectionService Corruption() => new(
            NullLogger<CorruptionDetectionService>.Instance,
            _configuration,
            _paths,
            rustProcessHelper: Fixture.RustHelper,
            notifications: null!,
            Fixture.Datasources,
            dbContextFactory: null!,
            Fixture.RepairOwner,
            Fixture.Tracker,
            new DatasourceCapabilityService(Fixture.Datasources),
            Idle(),
            _nginx,
            Fixture.State,
            Fixture.Checker);

        public void MountAnswers()
        {
            _mountAnswers.Set();
            _stuckListing.Join();
        }

        public void Dispose()
        {
            MountAnswers();
            _mountAnswers.Dispose();
            Stop.Dispose();
            Fixture.Dispose();
        }
    }
}
