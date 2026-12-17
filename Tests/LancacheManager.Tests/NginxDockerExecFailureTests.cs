using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.NginxLogRotationServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// Distinguishes Docker exec failures (stopped or restarting container, denied socket, daemon error)
/// from a shell-less container (exit 126/127) and a genuine negative answer printed by the in-container shell.
/// </summary>
public sealed class NginxDockerExecFailureTests
{
    [Theory]
    [InlineData(1, "Error response from daemon: container cache is not running")]
    [InlineData(125, "permission denied while trying to connect to the Docker daemon socket")]
    public async Task ConfiguredContainerNonZeroExecFailureKeepsEarlierAvailableAnswerAsync(int exitCode, string dockerError)
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        bool failExec = false;
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "cache"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            clock)
        {
            OnCommand = command => command.Label switch
            {
                "docker exec nginx-check" when failExec => new ProcessCommandResult { ExitCode = exitCode, Error = dockerError },
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-binary-found\n" },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        Assert.True(await service.CanReopenNginxAsync());

        clock.Advance(TimeSpan.FromSeconds(31));
        failExec = true;
        Assert.True(await service.CanReopenNginxAsync());
    }

    [Theory]
    [InlineData(126)]
    [InlineData(127)]
    public async Task ConfiguredContainerCannotRunShellReadsAsNoNginxAsync(int shellExitCode)
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-no-shell-" + Guid.NewGuid().ToString("N"));
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "cache"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            TimeProvider.System)
        {
            OnCommand = command => command.Label switch
            {
                "docker exec nginx-check" => new ProcessCommandResult
                {
                    ExitCode = shellExitCode,
                    Error = "OCI runtime exec failed: exec failed: unable to start container process: exec: \"sh\": executable file not found in $PATH"
                },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        NginxReopenAvailability availability = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(availability.Available);
        Assert.Equal(NginxReopenHint.EnablePidHost, availability.Hint);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(125, false)]
    [InlineData(126, true)]
    [InlineData(127, true)]
    public async Task FallbackContainerDetectionSeparatesDaemonFailureFromMissingShellAsync(int exitCode, bool expectEnablePidHost)
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-fallback-exec-" + Guid.NewGuid().ToString("N"));
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));
        RealDetectionNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            TimeProvider.System)
        {
            DockerPsOutput = "custom-app|custom/image:latest\n",
            NginxCheckExitCode = exitCode,
            HostProbeExitCode = 3
        };

        NginxReopenAvailability availability = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(availability.Available);
        if (expectEnablePidHost)
        {
            Assert.Equal(NginxReopenHint.EnablePidHost, availability.Hint);
        }
        else
        {
            Assert.NotEqual(NginxReopenHint.EnablePidHost, availability.Hint);
        }
    }

    [Theory]
    [InlineData("identity", 1)]
    [InlineData("identity", 125)]
    [InlineData("ownership", 1)]
    [InlineData("ownership", 125)]
    public async Task UnconfiguredContainerExecFailureStopsLogStepInsteadOfDroppingWriterAsync(string phase, int exitCode)
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-writer-exec-fail-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");

        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "cache-a\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(("cache-a", [(logs, "/logs")]))
                },
                "docker nginx writer identity" when phase == "identity" => new ProcessCommandResult
                {
                    ExitCode = exitCode,
                    Error = "Error response from daemon: Container cache-a is restarting"
                },
                "docker nginx writer identity" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = "71|owned\nnginx-master-scan-ok\n"
                },
                "docker nginx writer ownership" => new ProcessCommandResult
                {
                    ExitCode = exitCode,
                    Error = "Error response from daemon: Container cache-a is restarting"
                },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            TimeoutException thrown = await Assert.ThrowsAsync<TimeoutException>(() =>
                service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: false));

            Assert.Contains("cache-a", thrown.Message, StringComparison.Ordinal);
            Assert.Contains($"exit code {exitCode}", thrown.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(126)]
    [InlineData(127)]
    public async Task UnconfiguredContainerWithoutShellDoesNotBlockLogStepAsync(int shellExitCode)
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-writer-no-shell-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");

        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "distroless-sidecar\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(("distroless-sidecar", [(logs, "/logs")]))
                },
                "docker nginx writer identity" => new ProcessCommandResult
                {
                    ExitCode = shellExitCode,
                    Error = "exec: \"sh\": executable file not found in $PATH"
                },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            await using NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false);

            Assert.Empty(check.Writers);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
