using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.NginxLogRotationServiceTests;

namespace LancacheManager.Tests;

/// <summary>
/// A `docker exec` that fails before it reaches the container's shell (a stopped or restarting container, a denied
/// Docker socket) exits non-zero just like a shell that found no nginx. That failure says nothing about nginx, so the
/// reopen check must not answer "no nginx container" and must not tell the person to enable `pid: host`.
/// </summary>
public sealed class NginxContainerCheckDockerFailureTests
{
    [Theory]
    [InlineData(true, "Error response from daemon: container cache is not running")]
    [InlineData(true, "Error response from daemon: Container cache is restarting, wait until the container is running")]
    [InlineData(true, "permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock")]
    [InlineData(false, "Error response from daemon: Container lancache is restarting, wait until the container is running")]
    public async Task ADockerExecFailureIsNotReportedAsNoNginxAsync(bool configuredContainer, string dockerError)
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-exec-failure-" + Guid.NewGuid().ToString("N"));
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));
        TestPathResolver pathResolver = new(NullLogger.Instance) { DockerSocketAvailable = true };
        ProcessManager processManager = new(NullLogger<ProcessManager>.Instance);
        // docker exits 1 when the daemon refuses the exec, the same code `which nginx || command -v nginx` returns
        // when nginx is missing.
        ProcessCommandResult refusedExec = new() { ExitCode = 1, Error = dockerError };
        NginxReopenAvailability result;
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
                TimeProvider.System)
            {
                OnCommand = command => command.Label switch
                {
                    "docker exec nginx-check" => refusedExec,
                    // exit 3: the host nginx pid is not visible from here.
                    "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                    _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
                }
            };
            result = await service.GetNginxReopenAvailabilityAsync(datasource);
        }
        else
        {
            // The only LANCache-named container is restarting: docker ps still lists it, and its exec is refused.
            RealDetectionNginxLogRotationService service = new(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NginxLogRotation:Enabled"] = "true",
                    ["NginxLogRotation:ContainerName"] = "auto"
                }).Build(),
                processManager,
                pathResolver,
                TimeProvider.System)
            {
                DockerPsOutput = "lancache|myregistry/lancache:latest\n",
                NginxCheckExitCode = refusedExec.ExitCode,
                // exit 3: the host nginx pid is not visible from here.
                HostProbeExitCode = 3
            };
            result = await service.GetNginxReopenAvailabilityAsync(datasource);
        }

        Assert.True(
            result.Hint != NginxReopenHint.EnablePidHost,
            $"docker exec failed with \"{dockerError}\" (exit 1), and the reopen check answered " +
            $"Available={result.Available} with the enable pid: host hint, as if the container had no nginx");
    }
}
