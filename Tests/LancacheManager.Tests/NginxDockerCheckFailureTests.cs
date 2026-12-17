using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.NginxLogRotationServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// What the log step and the reopen availability check do when a Docker or host nginx command does
/// not answer: a configured writer that could not be listed stops the log step instead of being
/// skipped, the host probe cannot hold the check open, and a Docker check that did not answer never
/// replaces an earlier answer.
/// </summary>
public sealed class NginxDockerCheckFailureTests
{
    [Fact]
    public async Task ATimedOutContainerListStopsTheStepInsteadOfSkippingTheConfiguredWriterAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-list-timeout-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "lancache-a"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true,
            // docker ps blocked on a stuck daemon: it ends only when its 30 second limit stops it.
            Hangs = command => command.Label == "docker nginx writer list"
        };
        service.OnCommand = command => command.Label switch
        {
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[102]\n" },
            // A host nginx also writes the log, so skipping the configured container still finds a writer.
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "501|host-start\n" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        ResolvedDatasource source = new()
        {
            Name = "default",
            CachePath = root,
            ConfiguredLogPath = logs,
            LogPath = logs,
            LogFilePath = target,
            Enabled = true,
        };

        TimeoutException? unanswered = null;
        string[] signaled = [];
        try
        {
            await using NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false);
            signaled = check.Writers.Select(writer => writer.Name).ToArray();
        }
        catch (TimeoutException error)
        {
            unanswered = error;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        Assert.True(
            unanswered is not null,
            "docker ps timed out with 'lancache-a' configured, and the log step went ahead to signal only " +
            $"{string.Join(", ", signaled)} instead of stopping with 'lancache-a' unanswered");
        Assert.Contains("lancache-a", unanswered.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostProbeThatNeverAnswersStillEndsTheAvailabilityCheckAsync()
    {
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = false },
            TimeProvider.System)
        {
            // An sh that never exits ends only when a limit stops it.
            Hangs = command => command.Label == "host nginx signal probe"
        };

        Task<bool> answer = service.CanReopenNginxAsync();
        bool answered = await Task.WhenAny(answer, Task.Delay(TimeSpan.FromSeconds(60))) == answer;

        Assert.True(
            answered,
            "The host nginx probe held the reopen availability check for over 60 seconds, while every Docker check stops after 30");
        Assert.False(await answer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedDockerCheckKeepsTheEarlierAvailableAnswerAsync(bool configuredContainer)
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        TestPathResolver pathResolver = new(NullLogger.Instance) { DockerSocketAvailable = true };
        ProcessManager processManager = new(NullLogger<ProcessManager>.Instance);
        Func<Task<bool>> canReopen;
        Action failDockerCheck;
        if (configuredContainer)
        {
            TestNginxLogRotationService service = new(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NginxLogRotation:Enabled"] = "true",
                    ["NginxLogRotation:ContainerName"] = "cache"
                }).Build(),
                processManager,
                pathResolver,
                clock);
            service.OnCommand = command => command.Label switch
            {
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-binary-found\n" },
                // exit 3: the host nginx pid is not visible from here.
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            };
            canReopen = service.CanReopenNginxAsync;
            // The configured container's nginx check stops answering; its 30 second limit ends it.
            failDockerCheck = () => service.Hangs = command => command.Label == "docker exec nginx-check";
        }
        else
        {
            RealDetectionNginxLogRotationService service = new(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NginxLogRotation:Enabled"] = "true",
                    ["NginxLogRotation:ContainerName"] = "auto"
                }).Build(),
                processManager,
                pathResolver,
                clock)
            {
                DockerPsOutput = "lancache-monolithic|lancachenet/monolithic:latest\n",
                // exit 3: the host nginx pid is not visible from here.
                HostProbeExitCode = 3
            };
            canReopen = service.CanReopenNginxAsync;
            // docker ps stops answering; its 30 second limit ends it.
            failDockerCheck = () => service.HangDockerPs = true;
        }

        Assert.True(await canReopen());

        clock.Advance(TimeSpan.FromSeconds(31));
        failDockerCheck();
        bool afterFailedCheck = await canReopen();

        Assert.True(
            afterFailedCheck,
            "A Docker check that did not answer replaced the earlier Available reopen answer with Unavailable");
    }
}
