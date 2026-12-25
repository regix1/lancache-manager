using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Platform;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed class NginxLogRotationServiceTests
{
    private const string HostProbeCommand =
        "pid=$(cat /run/nginx.pid 2>/dev/null || cat /var/run/nginx.pid 2>/dev/null || " +
        "pgrep -f 'nginx[:] master' | head -1); if [ -z \"$pid\" ]; then exit 3; fi; " +
        "printf 'nginx-pid-visible\\n'; kill -0 \"$pid\"";

    [Fact]
    public async Task PrepareReopenCheckAsync_UnsupportedMappedDockerWriter_DeniesBeforePublicationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ds-impl-a-docker-denial-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:ContainerName"] = "alpha,beta"
        }).Build();
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false
        };
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "alpha\nbeta\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 0,
            Output = InspectOutput(("alpha", [(logs, "/logs")]), ("beta", [("C:\\unrelated", "/logs")]))
        });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "2|20\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        var source = new ResolvedDatasource
        {
            Name = "alpha",
            CachePath = root,
            ConfiguredLogPath = logs,
            LogPath = logs,
            LogFilePath = target,
            Enabled = true,
        };

        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true));

        // A refusal key from the errors family, which a reloaded card translates.
        Assert.Equal("errors.logs.windowsDockerUnsupported", error.StageKey);
        Assert.Equal("line", await File.ReadAllTextAsync(target));
        var operations = Path.Combine(root, "operations");
        Assert.True(!Directory.Exists(operations) ||
            !Directory.EnumerateFiles(operations, "nginx_log_*").Any());
        Assert.DoesNotContain(service.Commands, command => command.Label.Contains("signal", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_UnsupportedMappedDockerWriter_ReturnsLinuxHintAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ds-impl-a-docker-advisory-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            CommandDelay = TimeSpan.FromMilliseconds(20)
        };
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "alpha\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = InspectOutput(("alpha", [(logs, "/logs")])) });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        var source = new ResolvedDatasource
        {
            Name = "alpha",
            CachePath = root,
            ConfiguredLogPath = logs,
            LogPath = logs,
            LogFilePath = target,
            Enabled = true,
        };

        var result = await service.GetNginxReopenAvailabilityAsync(source);

        Assert.False(result.Available);
        Assert.Equal(NginxReopenRequirement.Required, result.Requirement);
        Assert.False(result.CheckOnAction);
        Assert.Equal(NginxReopenHint.UseLinuxManager, result.Hint);
        Assert.Equal("line", await File.ReadAllTextAsync(target));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_SlowWriterResolution_ReturnsImmediatelyAndCachesSingleFlightAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "ds-advisory-cache-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        TaskCompletionSource<bool> writerResolutionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ProcessCommandResult> writerResolutionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int writerResolutionCalls = 0;
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            OnCommandAsync = (CommandInvocation command, CancellationToken _) => command.Label switch
            {
                "docker nginx writer list" => StartSlowWriterListAsync(),
                "docker exec nginx-check" => writerResolutionGate.Task,
                "host nginx signal probe" => writerResolutionGate.Task,
                "docker nginx mount inspection" => Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = InspectOutput(("alpha", [(logs, "/logs")])) }),
                "docker nginx writer identity" => Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" }),
                "docker nginx writer ownership" => Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" }),
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label}")
            }
        };

        Task<ProcessCommandResult> StartSlowWriterListAsync()
        {
            Interlocked.Increment(ref writerResolutionCalls);
            writerResolutionStarted.TrySetResult(true);
            return writerResolutionGate.Task;
        }

        ResolvedDatasource source = CreateDatasource("alpha", root, logs, target);

        try
        {
            NginxReopenAvailability first = await service
                .GetNginxReopenAvailabilityAsync(source)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(writerResolutionGate.Task.IsCompleted);
            Assert.True(writerResolutionStarted.Task.IsCompletedSuccessfully);
            Assert.False(first.Available);
            Assert.Equal(NginxReopenHint.None, first.Hint);
            Assert.Equal(NginxReopenRequirement.Unknown, first.Requirement);
            Assert.Equal(NginxWriterProbe.CanCheckOnAction, first.CheckOnAction);
            Assert.DoesNotContain(service.Commands, command => command.Label == "docker exec nginx-check");

            NginxReopenAvailability second = await service
                .GetNginxReopenAvailabilityAsync(source)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(second.Available);
            Assert.Equal(NginxReopenHint.None, second.Hint);
            Assert.Equal(NginxReopenRequirement.Unknown, second.Requirement);
            Assert.Equal(NginxWriterProbe.CanCheckOnAction, second.CheckOnAction);
            Assert.Equal(1, Volatile.Read(ref writerResolutionCalls));
            Assert.DoesNotContain(service.Commands, command => command.Label == "docker exec nginx-check");

            writerResolutionGate.TrySetResult(new ProcessCommandResult { ExitCode = 0, Output = "alpha\n" });

            NginxReopenAvailability? resolved = null;
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                NginxReopenAvailability next = await service.GetNginxReopenAvailabilityAsync(source);
                if (next.Hint == NginxReopenHint.UseLinuxManager)
                {
                    resolved = next;
                    break;
                }

                await Task.Delay(10);
            }

            Assert.NotNull(resolved);
            Assert.False(resolved.Available);
            Assert.Equal(NginxReopenRequirement.Required, resolved.Requirement);
            Assert.False(resolved.CheckOnAction);
            Assert.Equal(NginxReopenHint.UseLinuxManager, resolved.Hint);

            NginxReopenAvailability cached = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(resolved, cached);
            Assert.Equal(1, Volatile.Read(ref writerResolutionCalls));
        }
        finally
        {
            writerResolutionGate.TrySetResult(new ProcessCommandResult { ExitCode = 1 });
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CanReopenNginxAsync_ContainerizedNginxWithBareMetalLogs_ReturnsTrueAsync()
    {
        // The log layout is bare-metal, but nginx itself is containerized and the host signal
        // path is unavailable. Availability must follow the runtime reopen paths, not log layout.
        var service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = ("lancache-monolithic", null);
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 1,
            Error = "kill: Operation not permitted"
        });

        var available = await service.CanReopenNginxAsync();

        Assert.True(available);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Empty(service.Commands);
        Assert.Single(service.ProcessResults);
    }

    [Fact]
    public async Task CanReopenNginxAsync_NoContainerAndHostSignalSucceeds_ReturnsTrueAsync()
    {
        var service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var available = await service.CanReopenNginxAsync();

        Assert.True(available);
        Assert.Equal(1, service.DetectionCalls);
        var invocation = Assert.Single(service.Commands);
        Assert.Equal("host nginx signal probe", invocation.Label);
        Assert.Equal(new[] { "-c", HostProbeCommand }, invocation.ArgumentList);
    }

    [Theory]
    [InlineData("kill: no process found")]
    [InlineData("kill: Operation not permitted")]
    public async Task CanReopenNginxAsync_NoContainerAndHostSignalFails_ReturnsFalseAsync(string error)
    {
        var service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1, Error = error });

        var available = await service.CanReopenNginxAsync();

        Assert.False(available);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task CanReopenNginxAsync_DockerSocketMissingAndHostSignalSucceeds_ReturnsTrueAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var available = await service.CanReopenNginxAsync();

        Assert.True(available);
        Assert.Equal(0, service.DetectionCalls);
        var invocation = Assert.Single(service.Commands);
        Assert.Equal(new[] { "-c", HostProbeCommand }, invocation.ArgumentList);
    }

    [Fact]
    public async Task CanReopenNginxAsync_DockerSocketMissingAndHostSignalFails_ReturnsFalseAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1 });

        var available = await service.CanReopenNginxAsync();

        Assert.False(available);
        Assert.Equal(0, service.DetectionCalls);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task CanReopenNginxAsync_BothTargetsCached_DoesNotProbeAgainWithinTtlAsync()
    {
        var timeProvider = new CacheStatusClock(
            new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            timeProvider,
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1 });

        var first = await service.CanReopenNginxAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(29));
        var second = await service.CanReopenNginxAsync();

        Assert.False(first);
        Assert.False(second);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task CanReopenNginxAsync_HostProbeThrows_ReturnsFalseAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());

        var available = await service.CanReopenNginxAsync();

        Assert.False(available);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_HostPidVisibleButSignalDenied_GrantsSignalPrivilegeAsync()
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-hint-denied-" + Guid.NewGuid().ToString("N"));
        TestNginxLogRotationService service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 1,
            Output = "nginx-pid-visible\n",
            Error = "kill: Operation not permitted"
        });
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(result.Available);
        Assert.Equal(NginxReopenHint.GrantSignalPrivilege, result.Hint);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_NoNginxContainerAndHostPidInvisible_EnablesPidHostAsync()
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-hint-pid-" + Guid.NewGuid().ToString("N"));
        TestNginxLogRotationService service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 3 });
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(result.Available);
        Assert.Equal(NginxReopenHint.EnablePidHost, result.Hint);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_StaleHostPidFile_EnablesPidHostAsync()
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-hint-stale-" + Guid.NewGuid().ToString("N"));
        TestNginxLogRotationService service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 1,
            Output = "nginx-pid-visible\n",
            Error = "kill: No such process"
        });
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(result.Available);
        Assert.Equal(NginxReopenHint.EnablePidHost, result.Hint);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_HintSharesAvailabilityCacheAsync()
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-hint-cache-" + Guid.NewGuid().ToString("N"));
        var timeProvider = new CacheStatusClock(
            new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.Zero));
        TestNginxLogRotationService service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            timeProvider,
            dockerSocketAvailable: true);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 3 });
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        bool available = await service.CanReopenNginxAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(29));
        NginxReopenAvailability status = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(available);
        Assert.False(status.Available);
        Assert.Equal(NginxReopenHint.EnablePidHost, status.Hint);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Single(service.Commands);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_Available_ReturnsNoHintAsync()
    {
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-hint-available-" + Guid.NewGuid().ToString("N"));
        TestNginxLogRotationService service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            dockerSocketAvailable: true);
        service.DetectionResult = ("lancache-monolithic", null);
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.True(result.Available);
        Assert.Equal(NginxReopenHint.None, result.Hint);
        Assert.Empty(service.Commands);
    }

    [Fact]
    public void DatasourceInfoDto_NginxReopenHint_UsesCamelCaseAndWritesNull()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        var unavailableJson = JsonSerializer.Serialize(new DatasourceInfoDto
        {
            NginxReopenAvailable = false,
            NginxReopenRequirement = NginxReopenRequirement.Unknown,
            NginxReopenCheckOnAction = true,
            NginxReopenHint = NginxReopenHint.GrantSignalPrivilege
        }, options);
        var availableJson = JsonSerializer.Serialize(new DatasourceInfoDto
        {
            NginxReopenAvailable = true,
            NginxReopenHint = null
        }, options);

        Assert.Contains("\"nginxReopenHint\":\"grantSignalPrivilege\"", unavailableJson, StringComparison.Ordinal);
        Assert.Contains("\"nginxReopenRequirement\":\"unknown\"", unavailableJson, StringComparison.Ordinal);
        Assert.Contains("\"nginxReopenCheckOnAction\":true", unavailableJson, StringComparison.Ordinal);
        Assert.Contains("\"nginxReopenHint\":null", availableJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_AutoDiscoverySkipsForeignObserverAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-owned-writer-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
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
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "observer\nlancache-manager-writer\n"
            },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(("observer", [(logs, "/logs")]), ("lancache-manager-writer", [(logs, "/logs")]))
            },
            "docker nginx writer identity" when command.Arguments.Contains("observer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "71|foreign\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" when command.Arguments.Contains("observer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 7 },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx verified reopen" when command.Arguments.Contains("observer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 23, Error = "foreign writer" },
            "docker nginx verified reopen" => new ProcessCommandResult { ExitCode = 0 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            var result = await service.CompleteReopenCheckAsync(check, physicalChange: true);

            var writer = Assert.Single(check.Writers);
            Assert.Equal("lancache-manager-writer", writer.Name);
            Assert.Equal(72, writer.ProcessId);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.DoesNotContain(service.Commands, command =>
                command.Label == "docker nginx verified reopen" &&
                command.Arguments.Contains("observer", StringComparison.Ordinal));
            Assert.Contains(service.Commands, command =>
                command.Label == "docker nginx verified reopen" &&
                command.Arguments.Contains("lancache-manager-writer", StringComparison.Ordinal));
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_DifferentMountDestinationsSelectsOwnedWriterAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-mapped-writer-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var identity = NginxWriterProbe.ReadIdentity(target);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "manager-observer\nruntime-manager\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[101]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("manager-observer", [("/fixture/logs", "/data/logs")]),
                    ("runtime-manager", [("/fixture/logs", logs)]),
                    ("writer", [("/fixture/logs", "/data/logs")]))
            },
            "docker manager mount namespace" when command.ArgumentList.Contains("runtime-manager") =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[101]\n" },
            "docker nginx file identity" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"{identity.First}|{identity.Second}\n"
            },
            "docker nginx writer identity" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|foreign\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 7 },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            "docker nginx verified reopen" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0 },
            "docker nginx verified reopen" => new ProcessCommandResult { ExitCode = 23, Error = "foreign writer" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            var writer = Assert.Single(check.Writers);
            Assert.Equal("writer", writer.Name);
            Assert.Equal(NginxReopenRequirement.Required, check.Requirement);
            var stat = Assert.Single(service.Commands, command =>
                command.Label == "docker nginx file identity" &&
                command.ArgumentList.Contains("writer"));
            Assert.Equal("/data/logs/access.log", stat.ArgumentList[^1]);

            var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.DoesNotContain(service.Commands, command =>
                command.Label == "docker nginx verified reopen" &&
                !command.Arguments.Contains("writer", StringComparison.Ordinal));
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ExplicitWriterUsesManagerInventoryMountsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-explicit-mapped-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var identity = NginxWriterProbe.ReadIdentity(target);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "writer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "runtime-manager\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[102]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/fixture/logs", logs)]),
                    ("writer", [("/fixture/logs", "/data/logs")]))
            },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[102]\n" },
            "docker nginx file identity" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"{identity.First}|{identity.Second}\n"
            },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            Assert.Equal("writer", Assert.Single(check.Writers).Name);
        }
        Assert.Contains(service.Commands, command => command.Label == "docker nginx writer list");
        Assert.DoesNotContain(service.Commands, command =>
            command.Label == "docker nginx writer identity" &&
            command.Arguments.Contains("runtime-manager", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_NestedAndIndependentMountsPreserveSuffixesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-nested-mounts-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "alpha");
        var serviceLogs = Path.Combine(alpha, "service");
        var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(serviceLogs);
        Directory.CreateDirectory(beta);
        var alphaTarget = Path.Combine(serviceLogs, "access.log");
        var betaTarget = Path.Combine(beta, "access.log");
        await File.WriteAllTextAsync(alphaTarget, "alpha");
        await File.WriteAllTextAsync(betaTarget, "beta");
        var alphaIdentity = NginxWriterProbe.ReadIdentity(alphaTarget);
        var betaIdentity = NginxWriterProbe.ReadIdentity(betaTarget);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "writer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "runtime-manager\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[103]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/host/alpha", alpha), ("/host/alpha-service", serviceLogs), ("/var/lib/docker/volumes/beta/_data", beta)]),
                    ("writer", [("/host/alpha", "/data/alpha"), ("/host/alpha-service", "/data/service"), ("/var/lib/docker/volumes/beta/_data", "/data/beta")]))
            },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[103]\n" },
            "docker nginx file identity" when command.ArgumentList[^1] == "/data/service/access.log" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{alphaIdentity.First}|{alphaIdentity.Second}\n"
                },
            "docker nginx file identity" when command.ArgumentList[^1] == "/data/beta/access.log" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{betaIdentity.First}|{betaIdentity.Second}\n"
                },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "73|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            "docker nginx verified reopen" => new ProcessCommandResult { ExitCode = 0 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var sources = new[]
        {
            CreateDatasource("alpha", root, serviceLogs, alphaTarget),
            CreateDatasource("beta", root, beta, betaTarget)
        };

        await using (var check = await service.PrepareReopenCheckAsync(
            sources,
            new[] { alphaTarget, betaTarget },
            expectsPublication: false))
        {
            Assert.Equal("writer", Assert.Single(check.Writers).Name);
            Assert.Empty(check.Proofs);
            Assert.Equal(2, check.OriginalIdentities.Count);

            var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);

            Assert.True(result.Success, result.ErrorMessage);
        }
        var statPaths = service.Commands
            .Where(command => command.Label == "docker nginx file identity")
            .Select(command => command.ArgumentList[^1])
            .ToList();
        Assert.Equal(new[] { "/data/service/access.log", "/data/beta/access.log" }, statPaths);
        Assert.Single(service.Commands, command => command.Label == "docker nginx writer identity");
        Assert.Single(service.Commands, command => command.Label == "docker nginx writer ownership");
        Assert.Single(service.Commands, command => command.Label == "docker nginx verified reopen");
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("stat-exit")]
    [InlineData("stat-malformed")]
    [InlineData("namespace")]
    [InlineData("partial")]
    [InlineData("different")]
    public async Task PrepareReopenCheckAsync_PerFileCoverageDoesNotUseAnotherPathsWriterAsync(string mode)
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-file-coverage-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "alpha");
        var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        var alphaTarget = Path.Combine(alpha, "access.log");
        var betaTarget = Path.Combine(beta, "access.log");
        await File.WriteAllTextAsync(alphaTarget, "alpha");
        await File.WriteAllTextAsync(betaTarget, "beta");
        var alphaIdentity = NginxWriterProbe.ReadIdentity(alphaTarget);
        var betaIdentity = NginxWriterProbe.ReadIdentity(betaTarget);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "writer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = mode == "namespace" ? "manager-a\nmanager-b\nwriter\n" : "manager-a\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[201]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = (mode is "partial" or "namespace"
                    ? InspectOutput(("manager-a", [("/host/alpha", alpha)]))
                    : InspectOutput(("manager-a", [("/host/alpha", alpha), ("/host/beta", beta)]))) +
                    (mode == "namespace" ? InspectOutput(("manager-b", [("/host/beta", beta)])) : string.Empty) +
                    InspectOutput(("writer", [("/host/alpha", "/data/alpha"), ("/host/beta", "/data/beta")]))
            },
            "docker manager mount namespace" when command.ArgumentList.Contains("manager-b") =>
                new ProcessCommandResult { ExitCode = 17, Error = "beta namespace denied" },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[201]\n" },
            "docker nginx writer identity" =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx file identity" when command.ArgumentList[^1] == "/data/alpha/access.log" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{alphaIdentity.First}|{alphaIdentity.Second}\n"
                },
            "docker nginx file identity" when mode == "stat-exit" =>
                new ProcessCommandResult { ExitCode = 17, Error = "beta identity denied" },
            "docker nginx file identity" when mode == "stat-malformed" =>
                new ProcessCommandResult { ExitCode = 0, Output = "not-an-identity\n" },
            "docker nginx file identity" when mode == "different" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{betaIdentity.First}|{betaIdentity.Second + 1}\n"
                },
            "docker nginx file identity" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{betaIdentity.First}|{betaIdentity.Second}\n"
                },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var sources = new[]
        {
            CreateDatasource("alpha", root, alpha, alphaTarget),
            CreateDatasource("beta", root, beta, betaTarget)
        };
        NginxReopenCheck? check = null;
        Exception? failure = null;
        try
        {
            try
            {
                check = await service.PrepareReopenCheckAsync(
                    sources,
                    new[] { alphaTarget, betaTarget },
                    expectsPublication: true);
            }
            catch (Exception error)
            {
                failure = error;
            }

            if (mode is "stat-exit" or "stat-malformed" or "namespace")
            {
                Assert.Null(check);
                Assert.NotNull(failure);
                if (mode == "stat-exit")
                {
                    Assert.Contains("beta identity denied", failure.Message, StringComparison.Ordinal);
                }
                else if (mode == "stat-malformed")
                {
                    Assert.Contains("invalid output", failure.Message, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Contains("beta namespace denied", failure.Message, StringComparison.Ordinal);
                }
                Assert.Empty(Directory.GetFiles(root, "nginx_log_check_*.json", SearchOption.AllDirectories));
                Assert.DoesNotContain(service.Commands, command => command.Label == "docker nginx verified reopen");
            }
            else
            {
                Assert.Null(failure);
                Assert.NotNull(check);
                Assert.Equal(NginxReopenRequirement.Required, check.Requirement);
                Assert.Equal("writer", Assert.Single(check.Writers).Name);
                var proof = Assert.Single(check.Proofs);
                Assert.Equal(betaTarget, proof.Path);
                Assert.True(proof.Validate());
                Assert.Equal(2, check.OriginalIdentities.Count);
                Assert.Equal(alphaIdentity, check.OriginalIdentities[alphaTarget]);
                Assert.Equal(proof.Identity, check.OriginalIdentities[betaTarget]);
                service.ValidateReopenCheck(check);
                var publication = JsonSerializer.Deserialize<NginxPublicationCheckFile>(
                    await File.ReadAllTextAsync(check.CheckPath!),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Assert.NotNull(publication);
                Assert.True(publication.Valid);
                Assert.Equal(
                    new[] { alphaTarget, betaTarget }.Order(StringComparer.Ordinal),
                    publication.Files.Select(file => file.TargetPath).Order(StringComparer.Ordinal));

                await check.DisposeAsync();
                check = null;
                Assert.False(proof.Validate());
            }

            Assert.Single(service.Commands, command => command.Label == "docker nginx writer identity");
            Assert.Single(service.Commands, command => command.Label == "docker nginx writer ownership");
        }
        finally
        {
            if (check is not null)
            {
                await check.DisposeAsync();
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_HostCoverageStaysWithItsSelectedPathAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-host-coverage-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "alpha");
        var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        var alphaTarget = Path.Combine(alpha, "access.log");
        var betaTarget = Path.Combine(beta, "access.log");
        await File.WriteAllTextAsync(alphaTarget, "alpha");
        await File.WriteAllTextAsync(betaTarget, "beta");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = false, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "host nginx writer identity" when command.ArgumentList.Contains(alphaTarget) =>
                new ProcessCommandResult { ExitCode = 0, Output = "501|alpha-start\n" },
            "host nginx writer identity" when command.ArgumentList.Contains(betaTarget) =>
                new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var sources = new[]
        {
            CreateDatasource("alpha", root, alpha, alphaTarget),
            CreateDatasource("beta", root, beta, betaTarget)
        };
        NginxHeldProof? proof = null;
        try
        {
            await using (var check = await service.PrepareReopenCheckAsync(
                sources,
                new[] { alphaTarget, betaTarget },
                expectsPublication: false))
            {
                Assert.Equal("host", Assert.Single(check.Writers).Name);
                proof = Assert.Single(check.Proofs);
                Assert.Equal(betaTarget, proof.Path);
                Assert.Equal(2, check.OriginalIdentities.Count);
                service.ValidateReopenCheck(check);
            }

            Assert.NotNull(proof);
            Assert.False(proof.Validate());
            var probes = service.Commands.Where(command => command.Label == "host nginx writer identity").ToList();
            Assert.Equal(2, probes.Count);
            Assert.All(probes, command => Assert.Equal(6, command.ArgumentList.Length));
            Assert.Single(probes, command => command.ArgumentList.Contains(alphaTarget));
            Assert.Single(probes, command => command.ArgumentList.Contains(betaTarget));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_SeparateFilesRetainSeparateWritersAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-separate-writers-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "alpha");
        var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        var alphaTarget = Path.Combine(alpha, "access.log");
        var betaTarget = Path.Combine(beta, "access.log");
        await File.WriteAllTextAsync(alphaTarget, "alpha");
        await File.WriteAllTextAsync(betaTarget, "beta");
        var alphaIdentity = NginxWriterProbe.ReadIdentity(alphaTarget);
        var betaIdentity = NginxWriterProbe.ReadIdentity(betaTarget);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "runtime-manager\nwriter-a\nwriter-b\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[202]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/host/alpha", alpha), ("/host/beta", beta)]),
                    ("writer-a", [("/host/alpha", "/data/alpha")]),
                    ("writer-b", [("/host/beta", "/data/beta")]))
            },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[202]\n" },
            "docker nginx writer identity" when command.Arguments.Contains("runtime-manager", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
            "docker nginx writer identity" when command.Arguments.Contains("writer-a", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "71|alpha-start\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|beta-start\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx file identity" when command.ArgumentList[^1] == "/data/alpha/access.log" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{alphaIdentity.First}|{alphaIdentity.Second}\n"
                },
            "docker nginx file identity" =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{betaIdentity.First}|{betaIdentity.Second}\n"
                },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            "docker nginx verified reopen" => new ProcessCommandResult { ExitCode = 0 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var sources = new[]
        {
            CreateDatasource("alpha", root, alpha, alphaTarget),
            CreateDatasource("beta", root, beta, betaTarget)
        };
        try
        {
            await using var check = await service.PrepareReopenCheckAsync(
                sources,
                new[] { alphaTarget, betaTarget },
                expectsPublication: false);

            Assert.Equal(new[] { "writer-a", "writer-b" }, check.Writers.Select(writer => writer.Name));
            Assert.Empty(check.Proofs);
            Assert.Equal(2, check.OriginalIdentities.Count);
            var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(2, service.Commands.Count(command => command.Label == "docker nginx writer ownership"));
            Assert.Equal(2, service.Commands.Count(command => command.Label == "docker nginx verified reopen"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_DisappearingUncoveredFileRejectsMixedPreparationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-missing-proof-" + Guid.NewGuid().ToString("N"));
        var alpha = Path.Combine(root, "alpha");
        var beta = Path.Combine(root, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        var alphaTarget = Path.Combine(alpha, "access.log");
        var betaTarget = Path.Combine(beta, "access.log");
        await File.WriteAllTextAsync(alphaTarget, "alpha");
        await File.WriteAllTextAsync(betaTarget, "beta");
        var alphaIdentity = NginxWriterProbe.ReadIdentity(alphaTarget);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "writer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" =>
                new ProcessCommandResult { ExitCode = 0, Output = "runtime-manager\nwriter\n" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[203]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/host/alpha", alpha)]),
                    ("writer", [("/host/alpha", "/data/alpha")]))
            },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[203]\n" },
            "docker nginx writer identity" =>
                new ProcessCommandResult { ExitCode = 0, Output = "71|alpha-start\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx file identity" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"{alphaIdentity.First}|{alphaIdentity.Second}\n"
            },
            "host nginx writer identity" when command.ArgumentList.Contains(betaTarget) => DeleteBeta(),
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var sources = new[]
        {
            CreateDatasource("alpha", root, alpha, alphaTarget),
            CreateDatasource("beta", root, beta, betaTarget)
        };
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.PrepareReopenCheckAsync(
                    sources,
                    new[] { alphaTarget, betaTarget },
                    expectsPublication: true));

            Assert.Contains(Path.GetFileName(betaTarget), error.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(root, "nginx_log_check_*.json", SearchOption.AllDirectories));
            Assert.DoesNotContain(service.Commands, command => command.Label == "docker nginx verified reopen");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        ProcessCommandResult DeleteBeta()
        {
            File.Delete(betaTarget);
            return new ProcessCommandResult { ExitCode = 1 };
        }
    }

    [Theory]
    [InlineData(0, "", "")]
    [InlineData(0, "not-a-namespace", "")]
    [InlineData(9, "", "namespace denied")]
    public async Task PrepareReopenCheckAsync_InvalidManagerNamespaceDoesNotClaimNoWriterAsync(
        int exitCode,
        string namespaceValue,
        string errorText)
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-namespace-failure-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "runtime-manager\n" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[104]\n" },
            "docker nginx mount inspection" =>
                new ProcessCommandResult { ExitCode = 0, Output = InspectOutput(("runtime-manager", [("/fixture/logs", logs)])) },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = exitCode, Output = namespaceValue, Error = errorText },
            "docker nginx file identity" => new ProcessCommandResult { ExitCode = 0, Output = "0|0\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true));

        Assert.Contains("docker manager mount namespace", error.Message, StringComparison.Ordinal);
        Assert.Contains($"exit code {exitCode}", error.Message, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(errorText))
        {
            Assert.Contains(errorText, error.Message, StringComparison.Ordinal);
        }
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(0, "not-an-identity")]
    [InlineData(11, "")]
    public async Task PrepareReopenCheckAsync_InvalidWriterFileIdentityDoesNotClaimNoWriterAsync(
        int exitCode,
        string identityValue)
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-file-identity-failure-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "runtime-manager\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[105]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/fixture/logs", logs)]),
                    ("writer", [("/fixture/logs", "/data/logs")]))
            },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[105]\n" },
            "docker nginx file identity" when command.ArgumentList.Contains("runtime-manager") =>
                new ProcessCommandResult { ExitCode = 0, Output = "0|0\n" },
            "docker nginx file identity" => new ProcessCommandResult
            {
                ExitCode = exitCode,
                Output = identityValue,
                Error = exitCode == 0 ? string.Empty : "stat denied"
            },
            "docker nginx writer identity" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true));

        Assert.Contains("docker nginx file identity", error.Message, StringComparison.Ordinal);
        Assert.Contains($"exit code {exitCode}", error.Message, StringComparison.Ordinal);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ForeignSameDestinationDoesNotSelectWriterAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-foreign-file-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var identity = NginxWriterProbe.ReadIdentity(target);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "runtime-manager\nwriter\n"
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[106]\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("runtime-manager", [("/host/right", logs)]),
                    ("writer", [("/host/foreign", logs), ("/host/right-old", "/data/logs-old")]))
            },
            "docker manager mount namespace" when command.ArgumentList.Contains("runtime-manager") =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[106]\n" },
            "docker manager mount namespace" =>
                new ProcessCommandResult { ExitCode = 0, Output = "mnt:[206]\n" },
            "docker nginx file identity" when command.ArgumentList.Contains("runtime-manager") =>
                new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{identity.First}|{identity.Second}\n"
                },
            "docker nginx file identity" => new ProcessCommandResult { ExitCode = 0, Output = "0|0\n" },
            "docker nginx writer identity" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|foreign\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 7 },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            Assert.Empty(check.Writers);
            Assert.Equal(NginxReopenRequirement.NotRequired, check.Requirement);
        }
        Assert.DoesNotContain(service.Commands, command => command.Label == "docker nginx verified reopen");
        Assert.DoesNotContain(service.Commands, command =>
            command.Label == "docker nginx file identity" &&
            command.ArgumentList[^1].StartsWith("/data/logs-old", StringComparison.Ordinal));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_FailedWriterListDoesNotClaimNoWriterAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-list-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" =>
                new ProcessCommandResult { ExitCode = 12, Error = "list denied" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, root, target);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true));

        Assert.Contains("docker nginx writer list", error.Message, StringComparison.Ordinal);
        Assert.Contains("exit code 12", error.Message, StringComparison.Ordinal);
        Assert.Contains("list denied", error.Message, StringComparison.Ordinal);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_HostWriterPassesSelectedIdentityArgumentsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-host-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var identity = NginxWriterProbe.ReadIdentity(target);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = false, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command =>
        {
            Assert.Equal("host nginx writer identity", command.Label);
            Assert.Contains("/proc/$pid/root", command.ArgumentList[1], StringComparison.Ordinal);
            Assert.DoesNotContain("readlink -f", command.ArgumentList[1], StringComparison.Ordinal);
            Assert.Equal(target, command.ArgumentList[^3]);
            Assert.Equal(identity.First.ToString(), command.ArgumentList[^2]);
            Assert.Equal(identity.Second.ToString(), command.ArgumentList[^1]);
            return new ProcessCommandResult { ExitCode = 0, Output = "81|host-owned\n" };
        };
        var source = CreateDatasource("default", root, root, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            var writer = Assert.Single(check.Writers);
            Assert.Equal(NginxWriterKind.Host, writer.Kind);
            Assert.Equal(81, writer.ProcessId);
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ForeignCandidateDoesNotHideOwnedCandidateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-candidates-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "writer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "writer\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(("writer", [(logs, "/logs")]))
            },
            "docker nginx writer identity" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "71|foreign\n72|owned\nnginx-master-scan-ok\n"
            },
            "docker nginx writer ownership" when command.Arguments.Contains("/proc/71/", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 7 },
            "docker nginx writer ownership" when command.Arguments.Contains("/proc/72/", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker nginx verified reopen" when command.Arguments.Contains("kill -USR1 72", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0 },
            "docker nginx verified reopen" => new ProcessCommandResult { ExitCode = 23, Error = "foreign writer" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        await using (var check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: false))
        {
            var result = await service.CompleteReopenCheckAsync(check, physicalChange: true);

            Assert.Equal(72, Assert.Single(check.Writers).ProcessId);
            Assert.True(result.Success, result.ErrorMessage);
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ConfiguredForeignObserverFailsBeforePublicationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-explicit-observer-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "observer"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "observer\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(("observer", [(logs, "/logs")]))
            },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|foreign\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 7 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true));

        Assert.Contains("could not be verified", error.Message, StringComparison.Ordinal);
        var operations = Path.Combine(root, "operations");
        Assert.True(!Directory.Exists(operations) ||
            !Directory.EnumerateFiles(operations, "nginx_log_*").Any());
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ThreeRunningContainers_IssuesSingleInspectCommandAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-single-inspect-" + Guid.NewGuid().ToString("N"));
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
            OnCommand = (CommandInvocation command) => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = "alpha\nbeta\ngamma\n"
                },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(
                        ("alpha", [(Path.Combine(root, "alpha-other"), "/other/alpha")]),
                        ("beta", [(logs, "/logs")]),
                        ("gamma", [(Path.Combine(root, "gamma-other"), "/other/gamma")]))
                },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false))
            {
                Assert.Equal("beta", Assert.Single(check.Writers).Name);
            }

            CommandInvocation inspect = Assert.Single(service.Commands, command => command.Label == "docker nginx mount inspection");
            Assert.Equal("inspect", inspect.ArgumentList[0]);
            Assert.Contains("alpha", inspect.ArgumentList);
            Assert.Contains("beta", inspect.ArgumentList);
            Assert.Contains("gamma", inspect.ArgumentList);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_ContainerMountsNotCoveringLogPath_SkipsExecAndChecksMatchingContainerAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-skip-unrelated-exec-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        string unrelatedPath = Path.Combine(root, "unrelated");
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
            OnCommand = (CommandInvocation command) => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = "unrelated\nnomounts\nwriter\n"
                },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(
                        ("unrelated", [(unrelatedPath, "/other")]),
                        ("nomounts", []),
                        ("writer", [(logs, "/logs")]))
                },
                "docker nginx writer identity" when command.Arguments.StartsWith("exec writer ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "88|owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" when command.Arguments.StartsWith("exec writer ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false))
            {
                Assert.Equal("writer", Assert.Single(check.Writers).Name);
            }

            Assert.DoesNotContain(service.Commands, command =>
                (command.Arguments.StartsWith("exec ", StringComparison.Ordinal) ||
                 command.ArgumentList.FirstOrDefault() == "exec") &&
                (command.Arguments.Contains("unrelated", StringComparison.Ordinal) ||
                 command.ArgumentList.Contains("unrelated") ||
                 command.Arguments.Contains("nomounts", StringComparison.Ordinal) ||
                 command.ArgumentList.Contains("nomounts")));
            Assert.Contains(service.Commands, command =>
                command.Label == "docker nginx writer identity" &&
                command.Arguments.StartsWith("exec writer ", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_PartialInspectNonZeroExit_ResolvesPresentContainersAndReportsMissingOneAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-partial-inspect-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        string uncoveredLogs = Path.Combine(root, "uncovered");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(uncoveredLogs);
        string target = Path.Combine(logs, "access.log");
        string uncoveredTarget = Path.Combine(uncoveredLogs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        await File.WriteAllTextAsync(uncoveredTarget, "line");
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
            OnCommand = (CommandInvocation command) => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = "alpha\nbeta\ngamma\n"
                },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 1,
                    Output = InspectOutput(("alpha", [(logs, "/logs")]), ("beta", [(logs, "/logs")])),
                    Error = "Error: No such object: gamma"
                },
                "docker nginx writer identity" when command.Arguments.StartsWith("exec alpha ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "71|alpha-owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" when command.Arguments.StartsWith("exec alpha ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                "docker nginx writer identity" when command.Arguments.StartsWith("exec beta ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "72|beta-owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" when command.Arguments.StartsWith("exec beta ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource coveredSource = CreateDatasource("covered", root, logs, target);
        ResolvedDatasource uncoveredSource = CreateDatasource("uncovered", root, uncoveredLogs, uncoveredTarget);

        try
        {
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { coveredSource },
                new[] { target },
                expectsPublication: false))
            {
                Assert.Equal(
                    new[] { "alpha", "beta" },
                    check.Writers.Select(writer => writer.Name).ToArray());
            }

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.PrepareReopenCheckAsync(
                    new[] { uncoveredSource },
                    new[] { uncoveredTarget },
                    expectsPublication: false));

            Assert.Contains("docker nginx mount inspection for 'gamma' failed with exit code 1", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("'alpha'", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("'beta'", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CompleteReopenCheckAsync_RequiredZeroChangeSignalsWriterAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });
        await using var check = CreateRequiredCheck("writer");

        var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(NginxReopenStatus.Succeeded, result.Status);
        Assert.Equal(NginxReopenRequirement.Required, result.Requirement);
        Assert.False(result.PartialPhysicalEffects);
        Assert.Equal("docker nginx verified reopen", Assert.Single(service.Commands).Label);
    }

    [Fact]
    public async Task CompleteReopenCheckAsync_RequiredZeroChangeFailureRetainsProcessDetailsAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 17,
            Error = "  kill: Operation not permitted  \n"
        });
        await using var check = CreateRequiredCheck("writer");

        var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);

        Assert.False(result.Success);
        Assert.Equal(NginxReopenStatus.Failed, result.Status);
        Assert.Equal(NginxReopenRequirement.Required, result.Requirement);
        Assert.False(result.PartialPhysicalEffects);
        Assert.Contains("writer", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("exit code 17", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("kill: Operation not permitted", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteReopenCheckAsync_EveryFailingWriterIsSignaledAndNamedAsync()
    {
        TestNginxLogRotationService service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 17,
            Error = "kill: Operation not permitted"
        });
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 19,
            Error = "kill: No such process"
        });
        await using var check = new NginxReopenCheck(
            Array.Empty<string>(),
            Array.Empty<string>(),
            new Dictionary<string, NginxFileIdentity>(),
            new[]
            {
                new NginxWriterIdentity(NginxWriterKind.Docker, "alpha", 71, "start"),
                new NginxWriterIdentity(NginxWriterKind.Docker, "beta", 72, "start")
            },
            NginxReopenRequirement.Required,
            Array.Empty<NginxHeldProof>(),
            null,
            null,
            expectsPublication: false);

        LogRotationResult result = await service.CompleteReopenCheckAsync(check, physicalChange: true);

        Assert.False(result.Success);
        Assert.Equal(NginxReopenStatus.Failed, result.Status);
        Assert.Equal(NginxReopenRequirement.Required, result.Requirement);
        Assert.True(result.PartialPhysicalEffects);
        Assert.Equal(2, service.Commands.Count(command => command.Label == "docker nginx verified reopen"));
        Assert.Contains("'alpha'", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("'beta'", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("exit code 17", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("exit code 19", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteReopenCheckAsync_NoWriterZeroChangeRemainsNotRequiredAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        await using var check = new NginxReopenCheck(
            Array.Empty<string>(),
            Array.Empty<string>(),
            new Dictionary<string, NginxFileIdentity>(),
            Array.Empty<NginxWriterIdentity>(),
            NginxReopenRequirement.NotRequired,
            Array.Empty<NginxHeldProof>(),
            null,
            null,
            expectsPublication: false);

        var result = await service.CompleteReopenCheckAsync(check, physicalChange: false);

        Assert.True(result.Success);
        Assert.Equal(NginxReopenStatus.NotRequired, result.Status);
        Assert.Equal(NginxReopenRequirement.NotRequired, result.Requirement);
        Assert.False(result.PartialPhysicalEffects);
        Assert.Empty(service.Commands);
    }

    [Fact]
    public async Task CompleteReopenCheckAsync_HungWriterSignalFailsAndFreesTheLogLockAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-hung-signal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            service.Hangs = command => command.Label == "docker nginx verified reopen";
            await using var check = CreateRequiredCheck("writer");
            using var caller = new CancellationTokenSource();

            LogRotationResult result;
            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogRemoval,
                LogFileLockKind.Rewrite,
                caller.Token))
            {
                result = await service.CompleteReopenCheckAsync(check, physicalChange: true, caller.Token)
                    .WaitAsync(TimeSpan.FromSeconds(45));
            }

            Assert.False(result.Success);
            Assert.Equal(NginxReopenStatus.Failed, result.Status);
            Assert.Equal(NginxReopenRequirement.Required, result.Requirement);
            Assert.True(result.PartialPhysicalEffects);
            Assert.Contains("writer", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal("docker nginx verified reopen", Assert.Single(service.Commands).Label);
            await harness.Owner.WaitForLogStepAsync(active: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ScheduledRotationWaitsForTheLogStepBeforeItReopensNginxAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            service.DetectionResult = (null, "No container with nginx found");
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\n" });
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            Task run;
            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogRemoval,
                LogFileLockKind.Rewrite,
                CancellationToken.None))
            {
                run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
                // While a log step holds the lock, the rotation waits and signals nothing.
                Assert.NotSame(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2))));
                Assert.Empty(service.Commands);
            }

            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(
                new[] { "host nginx writer identity", "host nginx verified reopen" },
                service.Commands.Select(command => command.Label));
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ScheduledRotationRunsWhileAnImportPassAndTheSpeedTrackerRunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-reopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            service.DetectionResult = (null, "No container with nginx found");
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\n" });
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            Task run;
            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogProcessing,
                LogFileLockKind.Ingest,
                CancellationToken.None))
            {
                Assert.True(harness.Owner.TryBeginSpeedTrackerRun());
                run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(
                new[] { "host nginx writer identity", "host nginx verified reopen" },
                service.Commands.Select(command => command.Label));
            harness.Owner.EndSpeedTrackerRun();
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ACancelWhileTheRotationWaitsForALogStepEndsItCanceledWithoutSignalingAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogRemoval,
                LogFileLockKind.Rewrite,
                CancellationToken.None))
            {
                var run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
                OperationInfo? operation = null;
                for (var attempt = 0; attempt < 200 && operation is null; attempt++)
                {
                    operation = harness.Tracker.GetActiveOperations(OperationType.LogRotation).FirstOrDefault();
                    if (operation is null)
                    {
                        await Task.Delay(25);
                    }
                }
                Assert.NotNull(operation);

                harness.Tracker.CancelOperation(operation.Id);
                await run.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Empty(service.Commands);
                Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(operation.Id)!.Status);
            }
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AHungDockerCommandFailsTheScheduledRotationAfterItsLimitAndFreesTheLogLockAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-hung-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            service.DetectionResult = ("lancache", null);
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\nnginx-master-scan-ok\n" });
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
            service.Hangs = command => command.Label == "docker nginx verified reopen";
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
            OperationInfo? operation = null;
            for (var attempt = 0; attempt < 200 && operation is null; attempt++)
            {
                operation = harness.Tracker.GetActiveOperations(OperationType.LogRotation).FirstOrDefault();
                if (operation is null)
                {
                    await Task.Delay(25);
                }
            }
            Assert.NotNull(operation);

            // It waits the real 30 seconds, as the log step's own signal limit test does.
            await run.WaitAsync(TimeSpan.FromSeconds(45));

            var ended = harness.Tracker.GetOperation(operation.Id)!;
            Assert.Equal(OperationStatus.Failed, ended.Status);
            // The run ends on a key the card translates; the limit's sentence stays on it as the error detail.
            Assert.Equal("signalr.generic.failed", ended.Message);
            Assert.Contains("30 seconds", ended.ErrorDetail, StringComparison.Ordinal);
            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogRemoval,
                LogFileLockKind.Rewrite,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
            {
            }
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task XOnTheRotationCardStopsAHungReopenAndEndsItCanceledAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-hung-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = CreateService(new CapturingLogger<NginxLogRotationService>());
            service.DetectionResult = ("lancache", null);
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\nnginx-master-scan-ok\n" });
            service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
            service.Hangs = command => command.Label == "docker nginx verified reopen";
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
            OperationInfo? operation = null;
            for (var attempt = 0; attempt < 200 && operation is null; attempt++)
            {
                operation = harness.Tracker.GetActiveOperations(OperationType.LogRotation).FirstOrDefault();
                if (operation is null)
                {
                    await Task.Delay(25);
                }
            }
            Assert.NotNull(operation);
            for (var attempt = 0;
                 attempt < 200 && !service.Commands.Any(command => command.Label == "docker nginx verified reopen");
                 attempt++)
            {
                await Task.Delay(25);
            }
            Assert.Contains(service.Commands, command => command.Label == "docker nginx verified reopen");

            harness.Tracker.CancelOperation(operation.Id);
            await run.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(OperationStatus.Canceled, harness.Tracker.GetOperation(operation.Id)!.Status);
            await using (await harness.Owner.LockLogFilesAsync(
                null,
                OperationType.LogRemoval,
                LogFileLockKind.Rewrite,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)))
            {
            }
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AutoDetectionMovesPastAContainerThatDoesNotAnswerToTheHostWriterAsync()
    {
        var service = CreateRealDetectionService(
            dockerSocketAvailable: true,
            hungContainer: "battlenet-prefill-a",
            hostWriterOutput: "4242|start\n",
            probeHostWriters: true);
        service.DockerPsOutput = "battlenet-prefill-a|ghcr.io/regix1/battlenet-prefill-daemon\nweb|nginx:alpine";
        service.NginxCheckExitCode = 0;
        service.NginxCheckOutput = "nginx-binary-missing\n";

        // It waits the real 30 seconds for the container that does not answer.
        var result = await service.ReopenNginxLogsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));

        Assert.True(result.Success);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task ARotationWhoseSecondWriterDoesNotAnswerEndsAmberNamingItAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-nginx-rotation-second-writer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using (var harness = await OperationRepairTests.RepairHarness.CreateAsync(root, start: false))
        {
            var service = new TestNginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NginxLogRotation:Enabled"] = "true",
                    ["NginxLogRotation:ContainerName"] = "one,two"
                }).Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                new TestPathResolver(NullLogger.Instance),
                TimeProvider.System)
            {
                OnCommand = command => command.Label switch
                {
                    "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "42|1234\nnginx-master-scan-ok\n" },
                    "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                    _ => new ProcessCommandResult { ExitCode = 0 }
                },
                Hangs = command => command.Label == "docker nginx verified reopen"
                    && command.Arguments.StartsWith("exec two ", StringComparison.Ordinal)
            };
            var rotation = new NginxLogRotationHostedService(
                service,
                new ConfigurationBuilder().AddInMemoryCollection().Build(),
                NullLogger<NginxLogRotationHostedService>.Instance,
                new TestPathResolver(NullLogger.Instance),
                harness.StateService,
                DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                harness.Tracker,
                harness.Owner);
            var executeWork = typeof(NginxLogRotationHostedService).GetMethod(
                "ExecuteWorkAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var run = (Task)executeWork.Invoke(rotation, [CancellationToken.None])!;
            OperationInfo? operation = null;
            for (var attempt = 0; attempt < 200 && operation is null; attempt++)
            {
                operation = harness.Tracker.GetActiveOperations(OperationType.LogRotation).FirstOrDefault();
                if (operation is null)
                {
                    await Task.Delay(25);
                }
            }
            Assert.NotNull(operation);

            // It waits the real 30 seconds for the second writer, as the hung reopen test above does.
            await run.WaitAsync(TimeSpan.FromSeconds(45));

            var ended = harness.Tracker.GetOperation(operation.Id)!;
            Assert.Equal(OperationStatus.Completed, ended.Status);
            var warning = Assert.Single(ended.Warnings);
            Assert.Equal("common.notifications.warnings.logReopenPartlyFailed", warning.StageKey);
            var errors = Assert.IsType<string>(warning.Context["errors"]);
            Assert.Contains("'two'", errors, StringComparison.Ordinal);
            Assert.Contains("30 seconds", errors, StringComparison.Ordinal);
            Assert.Contains(service.Commands, command =>
                command.Label == "docker nginx verified reopen"
                && command.Arguments.StartsWith("exec one ", StringComparison.Ordinal));
        }
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("docker nginx writer identity", true)]
    [InlineData("docker nginx writer identity", false)]
    [InlineData("docker nginx file identity", true)]
    [InlineData("docker nginx mount inspection", true)]
    [InlineData("docker manager mount namespace", true)]
    public async Task AStepWhoseNginxContainerDoesNotAnswerFailsNamingItAsync(
        string hangingLabel,
        bool anotherWriterAnswers)
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-unanswered-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var identity = NginxWriterProbe.ReadIdentity(target);
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = hangingLabel is "docker nginx file identity" or "docker manager mount namespace",
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == hangingLabel &&
                (command.Arguments.StartsWith("exec cache-a ", StringComparison.Ordinal) ||
                 command.Arguments.EndsWith(" cache-a", StringComparison.Ordinal) ||
                 command.ArgumentList.Contains("cache-a"))
        };
        // The manager namespace check runs only for a container whose mount destination holds the log.
        var destination = hangingLabel == "docker manager mount namespace" ? logs : "/logs";
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = anotherWriterAnswers ? "cache-a\ncache-b\n" : "cache-a\n"
            },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = anotherWriterAnswers
                    ? InspectOutput(command, ("cache-a", [(logs, destination)]), ("cache-b", [(logs, destination)]))
                    : InspectOutput(command, ("cache-a", [(logs, destination)]))
            },
            // Docker lists a container's mounts without asking the container, so it answers while a stuck one hangs.
            "docker nginx mount list" => new ProcessCommandResult { ExitCode = 0, Output = $"cache-a|{logs}\ncache-b|{logs}\n" },
            "docker nginx writer identity" when command.Arguments.Contains("cache-b", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|owned-a\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            // cache-b is not the manager's container: its mount namespace differs from the host mount namespace below.
            "docker manager mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[200]\n" },
            "docker nginx file identity" => new ProcessCommandResult { ExitCode = 0, Output = $"{identity.First}|{identity.Second}\n" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        // Batch inspect plus per-name fallback waits up to two 30-second limits when a container hangs.
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                .WaitAsync(TimeSpan.FromSeconds(90)));

        Assert.Contains("cache-a", error.Message, StringComparison.Ordinal);
        Assert.Contains("30 seconds", error.Message, StringComparison.Ordinal);
        if (hangingLabel == "docker nginx mount inspection" && anotherWriterAnswers)
        {
            Assert.Contains(service.Commands, command =>
                command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Contains("cache-b") &&
                !command.ArgumentList.Contains("cache-a"));
        }
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AnUnrelatedContainerWhoseInspectionHangsDoesNotStopTheStepAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-unrelated-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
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
            Hangs = command => command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Contains("db")
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "cache-b\ndb\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(command, ("cache-b", [(logs, "/logs")]))
            },
            // db mounts a bind folder outside the logs and a named volume that no answered container mounts.
            "docker nginx mount list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"cache-b|{logs}\ndb|{Path.Combine(root, "pgdata")},pgvolume\n"
            },
            "docker nginx writer identity" when command.Arguments.Contains("cache-b", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        // Batch inspect plus per-name fallback waits up to two 30-second limits for db.
        await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: true).WaitAsync(TimeSpan.FromSeconds(90)))
        {
            Assert.Equal("cache-b", Assert.Single(check.Writers).Name);
        }

        Assert.Single(service.Commands, command => command.Label == "docker nginx mount list");
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AHungContainerListedUnderSeveralNamesStillStopsTheStepAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-aliases-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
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
            Hangs = command => command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Contains("cache-a")
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "cache-a\ncache-b\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(command, ("cache-a", [(logs, "/logs")]), ("cache-b", [(logs, "/logs")]))
            },
            // Docker joins every name of a container another container links to, so cache-a is listed as "cache-a,other/cache".
            "docker nginx mount list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"cache-a,other/cache|{logs}\ncache-b|{logs}\n"
            },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        // Batch inspect plus per-name fallback waits up to two 30-second limits for cache-a.
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                .WaitAsync(TimeSpan.FromSeconds(90)));

        Assert.Contains("cache-a", error.Message, StringComparison.Ordinal);
        Assert.Contains("30 seconds", error.Message, StringComparison.Ordinal);
        Assert.Contains(service.Commands, command =>
            command.Label == "docker nginx mount inspection" &&
            command.ArgumentList.Contains("cache-b") &&
            !command.ArgumentList.Contains("cache-a"));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AStepWhoseManagerContainerDoesNotAnswerFailsNamingItAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-manager-" + Guid.NewGuid().ToString("N"));
        var logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        var target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ManagerInContainer = true,
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Contains("manager")
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "manager\ncache-b\n" },
            // The manager's own container is the one that does not answer, so the host path of the logs stays unknown.
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    command,
                    ("manager", [("/mnt/lancache/logs", "/data/logs")]),
                    ("cache-b", [("/mnt/lancache/logs", "/data/logs")]))
            },
            "docker nginx mount list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "manager|/mnt/lancache/logs\ncache-b|/mnt/lancache/logs\n"
            },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            "docker manager mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[200]\n" },
            "docker nginx file identity" => new ProcessCommandResult { ExitCode = 1 },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, logs, target);

        // Batch inspect plus per-name fallback waits up to two 30-second limits for manager.
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                .WaitAsync(TimeSpan.FromSeconds(90)));

        Assert.Contains("manager", error.Message, StringComparison.Ordinal);
        Assert.Contains("30 seconds", error.Message, StringComparison.Ordinal);
        Assert.Contains(service.Commands, command =>
            command.Label == "docker nginx mount inspection" &&
            command.ArgumentList.Contains("cache-b") &&
            !command.ArgumentList.Contains("manager"));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task AScheduledReopenWhoseDockerListHangsNamesTheTimeoutAsync()
    {
        var service = CreateRealDetectionService(dockerSocketAvailable: true, probeHostWriters: true);
        service.HangDockerPs = true;

        // It waits the real 30 seconds for the container list.
        var result = await service.ReopenNginxLogsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));

        Assert.False(result.Success);
        Assert.Contains("30 seconds", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("pid: host", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AScheduledReopenWhoseWriterIdentityHangsNamesTheContainerAsync()
    {
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "lancache"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance),
            TimeProvider.System)
        {
            Hangs = command => command.Label == "docker nginx writer identity"
        };

        // It waits the real 30 seconds for the writer identity read.
        var result = await service.ReopenNginxLogsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));

        Assert.False(result.Success);
        Assert.Contains("lancache", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("30 seconds", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASoleLancacheContainerThatDoesNotAnswerIsNotReplacedByAnotherNginxAsync()
    {
        var service = CreateRealDetectionService(dockerSocketAvailable: true, hungContainer: "lancache");
        service.DockerPsOutput = "lancache|lancachenet/generic\nswag|lscr.io/linuxserver/swag";
        service.NginxCheckExitCode = 0;
        service.NginxCheckOutput = "nginx-binary-found\n";

        // It waits the real 30 seconds for the nginx check and again for the writer identity read.
        var result = await service.ReopenNginxLogsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));

        Assert.False(result.Success);
        Assert.Contains("lancache", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("30 seconds", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("swag", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWriterLookupWhoseDockerInspectHangsFailsTheStepAfterItsLimitAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-lookup-hang-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == "docker nginx mount inspection"
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "lancache\n" },
            "docker nginx mount list" => new ProcessCommandResult { ExitCode = 0, Output = $"lancache|{root}\n" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, root, target);

        // It waits the real 30 seconds for the inspection.
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                .WaitAsync(TimeSpan.FromSeconds(45)));

        Assert.Contains("docker nginx mount inspection", error.Message, StringComparison.Ordinal);
        Assert.Contains("30 seconds", error.Message, StringComparison.Ordinal);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task XStopsAWriterLookupWhoseDockerInspectHangsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "nginx-writer-lookup-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var service = new TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = true,
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == "docker nginx mount inspection"
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "lancache\n" },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        var source = CreateDatasource("default", root, root, target);
        using var cancel = new CancellationTokenSource();

        var lookup = service.PrepareReopenCheckAsync(
            new[] { source },
            new[] { target },
            expectsPublication: true,
            cancel.Token);
        for (var attempt = 0;
             attempt < 200 && !service.Commands.Any(command => command.Label == "docker nginx mount inspection");
             attempt++)
        {
            await Task.Delay(25);
        }
        Assert.Contains(service.Commands, command => command.Label == "docker nginx mount inspection");
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(5)));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task XStopsAScheduledReopenWhoseHostWriterReadHangsAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.DetectionResult = (null, "No container with nginx found");
        service.ProbeHostWriters = true;
        service.Hangs = command => command.Label == "host nginx writer identity";
        using var cancel = new CancellationTokenSource();

        var reopen = service.ReopenNginxLogsAsync(cancel.Token);
        for (var attempt = 0;
             attempt < 200 && !service.Commands.Any(command => command.Label == "host nginx writer identity");
             attempt++)
        {
            await Task.Delay(25);
        }
        Assert.Contains(service.Commands, command => command.Label == "host nginx writer identity");
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reopen.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task AScheduledReopenWhoseHostWriterReadHangsFailsAfterItsLimitAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.DetectionResult = (null, "No container with nginx found");
        service.ProbeHostWriters = true;
        service.Hangs = command => command.Label == "host nginx writer identity";

        // It waits the real 30 seconds for the read.
        var result = await service.ReopenNginxLogsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));

        Assert.False(result.Success);
        Assert.Contains("30 seconds", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReopenNginxLogsAsync_NoContainer_SignalsHostWithExpectedCommandAsync()
    {
        var logger = new CapturingLogger<NginxLogRotationService>();
        var service = CreateService(logger);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var result = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Collection(
            service.Commands,
            identity =>
            {
                Assert.Equal("host nginx writer identity", identity.Label);
                Assert.Equal("sh", identity.FileName);
                Assert.Contains("nginx[:] master", identity.ArgumentList[1], StringComparison.Ordinal);
            },
            signal =>
            {
                Assert.Equal("host nginx verified reopen", signal.Label);
                Assert.Equal("sh", signal.FileName);
                Assert.Contains("/proc/42/stat", signal.ArgumentList[1], StringComparison.Ordinal);
                Assert.Contains("kill -USR1 42", signal.ArgumentList[1], StringComparison.Ordinal);
            });
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task HostProbeAndSignalCommands_UseSelfMatchProofNginxPatternAsync()
    {
        var service = CreateService(new CapturingLogger<NginxLogRotationService>());
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "42|1234\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var available = await service.CanReopenNginxAsync();
        var reopenResult = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.True(available);
        Assert.True(reopenResult.Success);
        Assert.Equal(3, service.Commands.Count);
        foreach (var invocation in service.Commands.Take(2))
        {
            Assert.Equal("sh", invocation.FileName);
            Assert.True(invocation.ArgumentList.Length >= 2);
            Assert.Contains("nginx[:] master", invocation.ArgumentList[1], StringComparison.Ordinal);
            Assert.DoesNotContain("nginx: master", invocation.ArgumentList[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ReopenNginxLogsAsync_HostPidNotVisible_ReturnsPidHostRemedyAsync()
    {
        var logger = new CapturingLogger<NginxLogRotationService>();
        var service = CreateService(logger);
        service.DetectionResult = (null, "No container with nginx found");
        service.ProcessResults.Enqueue(new ProcessCommandResult
        {
            ExitCode = 3,
            Error = string.Empty
        });

        var result = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.DockerSocketMissing);
        Assert.Contains("pid: host", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("CAP_KILL", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("code 3", result.ErrorMessage, StringComparison.Ordinal);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("pid: host", warning.Message, StringComparison.Ordinal);
        Assert.Contains("root is not required", warning.Message, StringComparison.Ordinal);
        Assert.Contains("CAP_KILL", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReopenNginxLogsAsync_HostSignalDenied_ReturnsFailureAndThrottlesActionableWarningAsync()
    {
        var logger = new CapturingLogger<NginxLogRotationService>();
        var timeProvider = new CacheStatusClock(new DateTimeOffset(2026, 7, 19, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(logger, timeProvider);
        service.DetectionResult = (
            null,
            "Docker socket not mounted. Add /var/run/docker.sock:/var/run/docker.sock to your volumes.");
        EnqueueDeniedResult(service, count: 3);

        var first = await service.ReopenNginxLogsAsync(CancellationToken.None);
        var second = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.False(first.Success);
        Assert.False(second.Success);
        Assert.True(first.DockerSocketMissing);
        Assert.Contains("Failed to reopen nginx writer", first.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        var third = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.False(third.Success);
        Assert.Equal(6, service.Commands.Count);
    }

    [Fact]
    public async Task ReopenNginxLogsAsync_ContainerFound_KeepsDockerSignalPathAsync()
    {
        var logger = new CapturingLogger<NginxLogRotationService>();
        var service = CreateService(logger);
        service.DetectionResult = ("lancache-monolithic", null);
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "1|5678\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var result = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, service.DetectionCalls);
        Assert.Collection(
            service.Commands,
            invocation =>
            {
                Assert.Equal("docker nginx writer identity", invocation.Label);
                Assert.Equal("docker", invocation.FileName);
                Assert.Contains("exec lancache-monolithic sh -c", invocation.Arguments, StringComparison.Ordinal);
                Assert.Empty(invocation.ArgumentList);
            },
            invocation =>
            {
                Assert.Equal("docker nginx writer ownership", invocation.Label);
                Assert.Equal("docker", invocation.FileName);
                Assert.Contains("/proc/1/ns/mnt", invocation.Arguments, StringComparison.Ordinal);
                Assert.Empty(invocation.ArgumentList);
            },
            invocation =>
            {
                Assert.Equal("docker nginx verified reopen", invocation.Label);
                Assert.Equal("docker", invocation.FileName);
                Assert.Contains("/proc/1/stat", invocation.Arguments, StringComparison.Ordinal);
                Assert.Contains("kill -USR1 1", invocation.Arguments, StringComparison.Ordinal);
                Assert.Empty(invocation.ArgumentList);
            });
    }

    [Fact]
    public async Task ARotationInWhichOneOfTwoWritersFailedEndsAmberAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "alpha,beta"
        }).Build();
        var service = new TestNginxLogRotationService(
            new CapturingLogger<NginxLogRotationService>(),
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            TimeProvider.System)
        {
            ProbeHostWriters = false
        };
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "2|20\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1, Error = "kill: Operation not permitted" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        var result = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Failed to reopen nginx writer 'alpha'", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("beta", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(
            2,
            service.Commands.Count(command => command.Label == "docker nginx verified reopen"));
    }

    [Fact]
    public async Task ARotationInWhichEveryWriterFailedEndsRedAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "alpha,beta"
        }).Build();
        var service = new TestNginxLogRotationService(
            new CapturingLogger<NginxLogRotationService>(),
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            TimeProvider.System)
        {
            ProbeHostWriters = false
        };
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "2|20\nnginx-master-scan-ok\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1, Error = "kill: Operation not permitted" });
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 1, Error = "kill: Operation not permitted" });

        var result = await service.ReopenNginxLogsAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("'alpha'", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("'beta'", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_SoleLancacheSidecarHasNoNginx_ReportsUnavailableAsync()
    {
        // Bare-metal nginx runs on the host; the only "lancache"-named container on the socket
        // is a database sidecar. It must not be mistaken for the reopen target, so availability
        // must fall through to the host signal path and report the pid-host remedy.
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-sidecar-missing-" + Guid.NewGuid().ToString("N"));
        RealDetectionNginxLogRotationService service = CreateRealDetectionService(dockerSocketAvailable: true);
        service.DockerPsOutput =
            "lancache-manager|ghcr.io/regix1/lancache-manager:dev\nlancache-db|internaldb:16";
        service.NginxCheckExitCode = 0;
        service.NginxCheckOutput = "nginx-binary-missing\n";
        service.HostProbeExitCode = 3;
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.False(result.Available);
        Assert.Equal(NginxReopenHint.EnablePidHost, result.Hint);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_SoleLancacheContainerHasNginx_ReportsAvailableAsync()
    {
        // A single lancache-named container that actually runs nginx is still detected, so the
        // added nginx check does not regress legitimate monolithic setups.
        string missingLogs = Path.Combine(Path.GetTempPath(), "nginx-sole-present-" + Guid.NewGuid().ToString("N"));
        RealDetectionNginxLogRotationService service = CreateRealDetectionService(dockerSocketAvailable: true);
        service.DockerPsOutput = "lancache|myregistry/lancache:latest";
        service.NginxCheckExitCode = 0;
        service.NginxCheckOutput = "nginx-binary-found\n";
        ResolvedDatasource datasource = CreateDatasource("default", missingLogs, missingLogs, Path.Combine(missingLogs, "access.log"));

        NginxReopenAvailability result = await service.GetNginxReopenAvailabilityAsync(datasource);

        Assert.True(result.Available);
        Assert.Equal(NginxReopenHint.None, result.Hint);
    }

    [Theory]
    [InlineData("empty-folder")]
    [InlineData("listing-error")]
    public async Task GetNginxReopenAvailabilityAsync_ColdNonScanExits_DoNotBlockOnSlowProbeAsync(string mode)
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-cold-nonscan-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            Hangs = command => command.Label is "docker exec nginx-check" or "host nginx signal probe"
        };
        ResolvedDatasource source = mode == "empty-folder"
            ? CreateDatasource("alpha", root, logs, Path.Combine(logs, "access.log"))
            : CreateDatasource("alpha", root, null!, Path.Combine(logs, "access.log"));

        try
        {
            NginxReopenAvailability result = await service
                .GetNginxReopenAvailabilityAsync(source)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(result.Available);
            Assert.Equal(NginxReopenHint.None, result.Hint);
            Assert.Equal(NginxReopenRequirement.Unknown, result.Requirement);
            Assert.Equal(NginxWriterProbe.CanCheckOnAction, result.CheckOnAction);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_WriterScanThrows_CachesFailureForTtlAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-advisory-throw-cache-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            clock)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(("alpha", [(logs, "/logs")]))
                },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };
        ResolvedDatasource source = CreateDatasource("alpha", root, logs, target);

        try
        {
            await service.GetNginxReopenAvailabilityAsync(source);
            clock.Advance(TimeSpan.FromSeconds(1));
            await service.GetNginxReopenAvailabilityAsync(source);

            Assert.Equal(1, service.Commands.Count(command => command.Label == "docker nginx writer list"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_RefreshFailureKeepsEarlierAnswerForTtlAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-advisory-keep-earlier-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        bool failIdentity = false;
        TaskCompletionSource<bool> secondRefreshAttempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            clock)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(("alpha", [(logs, "/logs")]))
                },
                "docker nginx writer identity" when Volatile.Read(ref failIdentity) => FailSecondRefresh(),
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        ProcessCommandResult FailSecondRefresh()
        {
            secondRefreshAttempted.TrySetResult(true);
            return new ProcessCommandResult { ExitCode = 1 };
        }

        ResolvedDatasource source = CreateDatasource("alpha", root, logs, target);

        try
        {
            NginxReopenAvailability initial = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(NginxReopenHint.UseLinuxManager, initial.Hint);

            Volatile.Write(ref failIdentity, true);
            clock.Advance(TimeSpan.FromSeconds(31));

            NginxReopenAvailability staleRead = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(NginxReopenHint.UseLinuxManager, staleRead.Hint);
            await secondRefreshAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(50);

            clock.Advance(TimeSpan.FromSeconds(1));
            NginxReopenAvailability afterFailure = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(NginxReopenHint.UseLinuxManager, afterFailure.Hint);
            Assert.Equal(NginxReopenRequirement.Required, afterFailure.Requirement);
            Assert.False(afterFailure.CheckOnAction);
            Assert.Equal(2, service.Commands.Count(command => command.Label == "docker nginx writer list"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CanReopenNginxAsync_ProbeThrowsAfterTtl_KeepsEarlierAvailableAnswerAsync()
    {
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        TestNginxLogRotationService service = CreateService(
            new CapturingLogger<NginxLogRotationService>(),
            clock,
            dockerSocketAvailable: false);
        service.ProcessResults.Enqueue(new ProcessCommandResult { ExitCode = 0 });

        bool first = await service.CanReopenNginxAsync();
        Assert.True(first);

        // Queue is now empty, so the next host signal probe throws InvalidOperationException.
        clock.Advance(TimeSpan.FromSeconds(31));
        bool afterThrow = await service.CanReopenNginxAsync();
        Assert.True(afterThrow);

        clock.Advance(TimeSpan.FromSeconds(10));
        bool cachedAfterThrow = await service.CanReopenNginxAsync();
        Assert.True(cachedAfterThrow);
        Assert.Equal(2, service.Commands.Count);
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_BroadcastsEventOnlyWhenStoredAnswerChangesAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-advisory-signalr-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        var clock = new CacheStatusClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var notifications = new ScheduledRunReporterTests.CapturingNotificationService();
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:ContainerName"] = "alpha"
        }).Build();
        int ownershipCalls = 0;
        TaskCompletionSource<bool> secondRefreshFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            clock,
            notifications)
        {
            ReplaceDockerLogs = false,
            ProbeHostWriters = false,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(("alpha", [(logs, "/logs")]))
                },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "1|10\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" => FinishOwnership(),
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        ProcessCommandResult FinishOwnership()
        {
            if (Interlocked.Increment(ref ownershipCalls) == 2)
            {
                secondRefreshFinished.TrySetResult(true);
            }

            return new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" };
        }

        ResolvedDatasource source = CreateDatasource("alpha", root, logs, target);

        try
        {
            NginxReopenAvailability first = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(NginxReopenHint.UseLinuxManager, first.Hint);

            ScheduledRunReporterTests.CapturedEvent captured = await notifications
                .WhenEventAsync(SignalREvents.NginxReopenAvailabilityChanged)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SignalREvents.NginxReopenAvailabilityChanged, captured.EventName);
            Assert.Null(captured.Payload);
            Assert.Single(notifications.Events);

            clock.Advance(TimeSpan.FromSeconds(31));
            NginxReopenAvailability second = await service.GetNginxReopenAvailabilityAsync(source);
            Assert.Equal(NginxReopenHint.UseLinuxManager, second.Hint);
            await secondRefreshFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(50);

            Assert.Single(notifications.Events);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TwoUnrelatedContainersWhoseInspectionHangsFinishWithinTwoLimitsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-two-unrelated-hang-" + Guid.NewGuid().ToString("N"));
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
            Hangs = command => command.Label == "docker nginx mount inspection" &&
                (command.ArgumentList.Contains("db-1") || command.ArgumentList.Contains("db-2"))
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "cache-b\ndb-1\ndb-2\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(command, ("cache-b", [(logs, "/logs")]))
            },
            "docker nginx mount list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = $"cache-b|{logs}\ndb-1|{Path.Combine(root, "pg1")}\ndb-2|{Path.Combine(root, "pg2")}\n"
            },
            "docker nginx writer identity" when command.Arguments.Contains("cache-b", StringComparison.Ordinal) =>
                new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: true).WaitAsync(TimeSpan.FromSeconds(65)))
            {
                stopwatch.Stop();
                Assert.Equal("cache-b", Assert.Single(check.Writers).Name);
                Assert.True(
                    stopwatch.Elapsed < TimeSpan.FromSeconds(65),
                    $"Expected under 65 s for batch + concurrent per-name fallback, took {stopwatch.Elapsed.TotalSeconds:F1} s");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HungWriterListWithConfiguredContainerDoesNotRunPerNameInspectAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-hung-ps-configured-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = "alpha"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == "docker nginx writer list"
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                    .WaitAsync(TimeSpan.FromSeconds(45)));

            Assert.DoesNotContain(service.Commands, command =>
                command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Count(arg => arg == "alpha") == 1);
            Assert.DoesNotContain(service.Commands, command => command.Label == "docker nginx mount inspection");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HungContainerSharingNamedVolumeWithAnsweredContainerStillStopsTheStepAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-named-volume-hang-" + Guid.NewGuid().ToString("N"));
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
            Hangs = command => command.Label == "docker nginx mount inspection" &&
                command.ArgumentList.Contains("db")
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "cache-b\ndb\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    command,
                    ("cache-b", [("/var/lib/docker/volumes/shared-logs/_data", logs)]))
            },
            "docker nginx mount list" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "cache-b|shared-logs\ndb|shared-logs\n"
            },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
            "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            TimeoutException error = await Assert.ThrowsAsync<TimeoutException>(() =>
                service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                    .WaitAsync(TimeSpan.FromSeconds(90)));

            Assert.Contains("db", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_TmpfsMountWithEmptySourceIsSkippedAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-tmpfs-mount-" + Guid.NewGuid().ToString("N"));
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
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\nbeta\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(
                        ("alpha", [("", "/tmp"), (logs, "/logs")]),
                        ("beta", [(Path.Combine(root, "other"), "/other")]))
                },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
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

            Assert.Equal("alpha", Assert.Single(check.Writers).Name);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A cache removal hands its check to the child although the child publishes no log. A log delete hands it to
    /// no child, so none is written.
    /// </summary>
    [Fact]
    public async Task PrepareReopenCheckAsync_AChildThatPublishesNothingStillFindsItsCheckAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-check-file-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false))
            {
                var child = new ProcessStartInfo();
                NginxLogRotationService.AttachPublicationCheck(check, child);

                Assert.True(File.Exists(child.Environment["LANCACHE_LOG_CHECK"]));
            }

            await using NginxReopenCheck unread = await service.PrepareReopenCheckAsync(
                new[] { source },
                new[] { target },
                expectsPublication: false,
                childReadsCheck: false);

            Assert.Equal(target, Assert.Single(unread.OriginalIdentities).Key);
            Assert.Empty(Directory.GetFiles(root, "nginx_log_*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReopenCheckAsync_MountPathWithPipeAndOuterSpacesResolvesExactPathsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-pipe-spaces-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        NginxFileIdentity identity = NginxWriterProbe.ReadIdentity(target);
        const string hostSource = " /host/a|b ";
        const string writerDestination = " /logs/c|d ";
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
            ProbeHostWriters = true,
            ReplaceDockerLogs = true,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "runtime-manager\nwriter\n" },
                "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[301]\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = InspectOutput(
                        ("runtime-manager", [(hostSource, logs)]),
                        ("writer", [(hostSource, writerDestination)]))
                },
                "docker manager mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[301]\n" },
                "docker nginx writer identity" when command.Arguments.Contains("writer", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "72|owned\nnginx-master-scan-ok\n" },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
                "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
                "docker nginx file identity" => new ProcessCommandResult
                {
                    ExitCode = 0,
                    Output = $"{identity.First}|{identity.Second}\n"
                },
                "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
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

            Assert.Equal("writer", Assert.Single(check.Writers).Name);
            CommandInvocation stat = Assert.Single(service.Commands, command =>
                command.Label == "docker nginx file identity" &&
                command.ArgumentList.Contains("writer"));
            Assert.Equal($"{writerDestination}/access.log", stat.ArgumentList[^1]);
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
    [InlineData("/alpha")]
    [InlineData("abcdef012345")]
    public async Task PrepareReopenCheckAsync_ConfiguredNameMatchesLeadingSlashAndIdPrefixAsync(string configuredName)
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-configured-match-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:ContainerName"] = configuredName
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            TimeProvider.System)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = true,
            OnCommand = command => command.Label switch
            {
                "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\ngone\n" },
                "docker nginx mount inspection" => new ProcessCommandResult
                {
                    ExitCode = 1,
                    Output = InspectContainerLine("alpha", [(logs, "/logs")], id: "abcdef01234567890abcdef01234567890"),
                    Error = "Error: No such object: gone"
                },
                "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "71|owned\nnginx-master-scan-ok\n" },
                "docker nginx writer ownership" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-pid-owned\n" },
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

            Assert.Equal(configuredName, Assert.Single(check.Writers).Name);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetNginxReopenAvailabilityAsync_FakeSlowDockerExecutable_ReturnsUnderOneSecondAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "nginx-fake-docker-timing-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string target = Path.Combine(logs, "access.log");
        await File.WriteAllTextAsync(target, "line");

        string dockerPath = Path.Combine(root, "fake-docker");
        string escapedLogs = logs.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string script = string.Join(
            "\n",
            "#!/bin/sh",
            "cmd=\"$1\"",
            "case \"$cmd\" in",
            "  ps)",
            "    i=1",
            "    while [ \"$i\" -le 50 ]; do",
            "      printf 'container-%02d\\n' \"$i\"",
            "      i=$((i + 1))",
            "    done",
            "    exit 0",
            "    ;;",
            "  inspect)",
            "    sleep 3",
            $"    printf '{{\"Id\":\"000000000001\",\"Name\":\"/container-01\",\"Mounts\":[{{\"Source\":\"{escapedLogs}\",\"Destination\":\"/logs\"}}]}}\\n'",
            "    i=2",
            "    while [ \"$i\" -le 50 ]; do",
            "      printf '{\"Id\":\"0000000000%02d\",\"Name\":\"/container-%02d\",\"Mounts\":[{\"Source\":\"/unrelated\",\"Destination\":\"/other\"}]}\\n' \"$i\" \"$i\"",
            "      i=$((i + 1))",
            "    done",
            "    exit 0",
            "    ;;",
            "  exec)",
            "    sleep 0.2",
            "    case \"$*\" in",
            "      *'nginx: master'*)",
            "        printf '72|owned\\nnginx-master-scan-ok\\n'",
            "        exit 0",
            "        ;;",
            "      *'readlink'*)",
            "        printf 'nginx-pid-owned\\n'",
            "        exit 0",
            "        ;;",
            "      *)",
            "        exit 1",
            "        ;;",
            "    esac",
            "    ;;",
            "esac",
            "exit 1") + "\n";
        ExecutableFile.Write(dockerPath, script);

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "auto"
        }).Build();
        var service = new FakeDockerNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true, Root = root },
            dockerPath)
        {
            ProbeHostWriters = false,
            ReplaceDockerLogs = false
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            Stopwatch firstWatch = Stopwatch.StartNew();
            NginxReopenAvailability first = await service.GetNginxReopenAvailabilityAsync(source);
            firstWatch.Stop();

            Assert.True(
                firstWatch.Elapsed < TimeSpan.FromSeconds(1),
                $"Cold call took {firstWatch.ElapsedMilliseconds} ms");
            Assert.False(first.Available);
            Assert.Equal(NginxReopenHint.None, first.Hint);
            Assert.Equal(NginxReopenRequirement.Unknown, first.Requirement);
            Assert.Equal(NginxWriterProbe.CanCheckOnAction, first.CheckOnAction);

            Stopwatch secondWatch = Stopwatch.StartNew();
            NginxReopenAvailability second = await service.GetNginxReopenAvailabilityAsync(source);
            secondWatch.Stop();

            Assert.True(
                secondWatch.Elapsed < TimeSpan.FromSeconds(1),
                $"Second cold call during refresh took {secondWatch.ElapsedMilliseconds} ms");
            Assert.False(second.Available);
            Assert.Equal(NginxReopenRequirement.Unknown, second.Requirement);

            NginxReopenAvailability? resolved = null;
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                NginxReopenAvailability next = await service.GetNginxReopenAvailabilityAsync(source);
                if (next.Hint == NginxReopenHint.UseLinuxManager)
                {
                    resolved = next;
                    break;
                }

                await Task.Delay(50);
            }

            Assert.NotNull(resolved);
            Assert.Equal(NginxReopenHint.UseLinuxManager, resolved.Hint);
            Assert.Equal(NginxReopenRequirement.Required, resolved.Requirement);
            Assert.False(resolved.CheckOnAction);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TwoCoveredContainersWithHungManagerNamespaceFinishWithinOneLimitAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-two-manager-ns-hang-" + Guid.NewGuid().ToString("N"));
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
            ProbeHostWriters = true,
            ReplaceDockerLogs = true,
            Hangs = command => command.Label == "docker manager mount namespace"
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\nbeta\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("alpha", [("/host/logs", logs)]),
                    ("beta", [("/host/logs", logs)]))
            },
            "host mount namespace" => new ProcessCommandResult { ExitCode = 0, Output = "mnt:[107]\n" },
            "docker nginx writer identity" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-master-scan-ok\n" },
            "host nginx writer identity" => new ProcessCommandResult { ExitCode = 1 },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() =>
                service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                    .WaitAsync(TimeSpan.FromSeconds(45)));
            stopwatch.Stop();

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(45),
                $"Expected under 45 s for concurrent manager namespace pass, took {stopwatch.Elapsed.TotalSeconds:F1} s");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TwoCoveredContainersWithHungWriterIdentityFinishWithinOneLimitAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "nginx-two-writer-id-hang-" + Guid.NewGuid().ToString("N"));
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
            Hangs = command => command.Label == "docker nginx writer identity"
        };
        service.OnCommand = command => command.Label switch
        {
            "docker nginx writer list" => new ProcessCommandResult { ExitCode = 0, Output = "alpha\nbeta\n" },
            "docker nginx mount inspection" => new ProcessCommandResult
            {
                ExitCode = 0,
                Output = InspectOutput(
                    ("alpha", [(logs, "/logs")]),
                    ("beta", [(logs, "/logs")]))
            },
            _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
        };
        ResolvedDatasource source = CreateDatasource("default", root, logs, target);

        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() =>
                service.PrepareReopenCheckAsync(new[] { source }, new[] { target }, expectsPublication: true)
                    .WaitAsync(TimeSpan.FromSeconds(45)));
            stopwatch.Stop();

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(45),
                $"Expected under 45 s for concurrent writer identity pass, took {stopwatch.Elapsed.TotalSeconds:F1} s");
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
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task CanReopenNginxAsync_MultipleConfiguredContainers_ChecksEachContainerIndividuallyAsync(
        int secondContainerExitCode,
        bool expectedAvailable)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NginxLogRotation:Enabled"] = "true",
            ["NginxLogRotation:ContainerName"] = "a,b"
        }).Build();
        TestNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            TimeProvider.System)
        {
            OnCommand = command => command.Label switch
            {
                "docker exec nginx-check" when command.Arguments.StartsWith("exec a ", StringComparison.Ordinal) =>
                    new ProcessCommandResult { ExitCode = 0, Output = "nginx-binary-found\n" },
                "docker exec nginx-check" when command.Arguments.StartsWith("exec b ", StringComparison.Ordinal) =>
                    new ProcessCommandResult
                    {
                        ExitCode = 0,
                        Output = secondContainerExitCode == 0 ? "nginx-binary-found\n" : "nginx-binary-missing\n"
                    },
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-binary-missing\n" },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        bool available = await service.CanReopenNginxAsync();

        Assert.Equal(expectedAvailable, available);
        Assert.Single(service.Commands, command =>
            command.Label == "docker exec nginx-check" &&
            command.Arguments.StartsWith("exec a ", StringComparison.Ordinal));
        Assert.Single(service.Commands, command =>
            command.Label == "docker exec nginx-check" &&
            command.Arguments.StartsWith("exec b ", StringComparison.Ordinal));
        Assert.DoesNotContain(service.Commands, command =>
            command.Arguments.Contains("a,b", StringComparison.Ordinal) ||
            command.ArgumentList.Contains("a,b"));
    }

    [Fact]
    public async Task CanReopenNginxAsync_ConfiguredContainerAnswersNoNginxAfterAvailable_ReturnsFalseAsync()
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        string nginxCheckOutput = "nginx-binary-found\n";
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
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = 0, Output = nginxCheckOutput },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        Assert.True(await service.CanReopenNginxAsync());

        clock.Advance(TimeSpan.FromSeconds(31));
        nginxCheckOutput = "nginx-binary-missing\n";
        Assert.False(await service.CanReopenNginxAsync());
    }

    [Fact]
    public async Task CanReopenNginxAsync_ConfiguredContainerCheckThrowsAfterAvailable_KeepsEarlierAvailableAnswerAsync()
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        bool throwCheck = false;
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
                "docker exec nginx-check" when throwCheck => throw new InvalidOperationException("docker failed to start"),
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = 0, Output = "nginx-binary-found\n" },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = 3 },
                _ => throw new InvalidOperationException($"Unexpected command: {command.Label} {command.Arguments}")
            }
        };

        Assert.True(await service.CanReopenNginxAsync());

        clock.Advance(TimeSpan.FromSeconds(31));
        throwCheck = true;
        Assert.True(await service.CanReopenNginxAsync());
    }

    [Fact]
    public async Task CanReopenNginxAsync_FallbackContainerCheckThrowsAfterAvailable_KeepsEarlierAvailableAnswerAsync()
    {
        CacheStatusClock clock = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        RealDetectionNginxLogRotationService service = new(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            }).Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = true },
            clock)
        {
            DockerPsOutput = "custom-cache|custom/image:latest\n",
            NginxCheckExitCode = 0,
            NginxCheckOutput = "nginx-binary-found\n",
            HostProbeExitCode = 3
        };

        Assert.True(await service.CanReopenNginxAsync());

        clock.Advance(TimeSpan.FromSeconds(31));
        service.ThrowOnNginxCheck = true;
        Assert.True(await service.CanReopenNginxAsync());
    }

    private static RealDetectionNginxLogRotationService CreateRealDetectionService(
        bool dockerSocketAvailable,
        string? hungContainer = null,
        string? hostWriterOutput = null,
        bool? probeHostWriters = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            })
            .Build();

        return new RealDetectionNginxLogRotationService(
            new CapturingLogger<NginxLogRotationService>(),
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance)
            {
                DockerSocketAvailable = dockerSocketAvailable
            },
            TimeProvider.System)
        {
            HungContainer = hungContainer,
            HostWriterOutput = hostWriterOutput,
            ProbeHostWriters = probeHostWriters
        };
    }

    private static TestNginxLogRotationService CreateService(
        CapturingLogger<NginxLogRotationService> logger,
        TimeProvider? timeProvider = null,
        bool dockerSocketAvailable = false)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NginxLogRotation:Enabled"] = "true",
                ["NginxLogRotation:ContainerName"] = "auto"
            })
            .Build();

        return new TestNginxLogRotationService(
            logger,
            configuration,
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new TestPathResolver(NullLogger.Instance)
            {
                DockerSocketAvailable = dockerSocketAvailable
            },
            timeProvider ?? TimeProvider.System);
    }

    private static void EnqueueDeniedResult(TestNginxLogRotationService service, int count)
    {
        for (int i = 0; i < count; i++)
        {
            service.ProcessResults.Enqueue(new ProcessCommandResult
            {
                ExitCode = 0,
                Output = "42|1234\n"
            });
            service.ProcessResults.Enqueue(new ProcessCommandResult
            {
                ExitCode = 1,
                Error = "kill: Operation not permitted"
            });
        }
    }

    internal static ResolvedDatasource CreateDatasource(
        string name,
        string cache,
        string logs,
        string target) => new()
        {
            Name = name,
            CachePath = cache,
            ConfiguredLogPath = logs,
            LogPath = logs,
            LogFilePath = target,
            Enabled = true,
        };

    private static NginxReopenCheck CreateRequiredCheck(string writer) => new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        new Dictionary<string, NginxFileIdentity>(),
        new[] { new NginxWriterIdentity(NginxWriterKind.Docker, writer, 71, "start") },
        NginxReopenRequirement.Required,
        Array.Empty<NginxHeldProof>(),
        null,
        null,
        expectsPublication: false);

    internal static string InspectOutput(
        params (string Name, (string Source, string Destination)[] Mounts)[] containers) =>
        string.Concat(containers.Select(container =>
            InspectContainerLine(container.Name, container.Mounts, id: null)));

    internal static string InspectOutput(
        CommandInvocation command,
        params (string Name, (string Source, string Destination)[] Mounts)[] containers) =>
        InspectOutput(containers.Where(container => command.ArgumentList.Contains(container.Name)).ToArray());

    internal static string InspectContainerLine(
        string name,
        IEnumerable<(string Source, string Destination)> mounts,
        string? id = null)
    {
        string formattedName = name.StartsWith('/') ? name : "/" + name;
        string formattedId = id ?? string.Empty;
        return JsonSerializer.Serialize(new
        {
            Id = formattedId,
            Name = formattedName,
            Mounts = mounts.Select(mount => new { mount.Source, mount.Destination }).ToArray()
        }) + "\n";
    }

    internal sealed class TestNginxLogRotationService : NginxLogRotationService
    {
        public TestNginxLogRotationService(
            ILogger<NginxLogRotationService> logger,
            IConfiguration configuration,
            ProcessManager processManager,
            IPathResolver pathResolver,
            TimeProvider timeProvider,
            ISignalRNotificationService? notifications = null)
            : base(logger, configuration, processManager, pathResolver, timeProvider, notifications)
        {
        }

        public (string? ContainerName, string? Error) DetectionResult { get; set; }
        public int DetectionCalls { get; private set; }
        public Queue<ProcessCommandResult> ProcessResults { get; } = new();
        public List<CommandInvocation> Commands { get; } = [];
        public Func<CommandInvocation, ProcessCommandResult>? OnCommand { get; set; }
        public Func<CommandInvocation, CancellationToken, Task<ProcessCommandResult>>? OnCommandAsync { get; set; }
        public TimeSpan CommandDelay { get; set; }
        public bool ProbeHostWriters { get; set; } = true;
        public bool ReplaceDockerLogs { get; set; } = true;
        public bool ManagerInContainer { get; set; }
        public Func<CommandInvocation, bool>? Hangs { get; set; }
        protected override bool CanProbeHostWriters => ProbeHostWriters;
        protected override bool CanReplaceDockerLogs => ReplaceDockerLogs;
        protected override bool ManagerRunsInContainer => ManagerInContainer;

        protected override Task<(string? ContainerName, string? Error)> FindMonolithicContainerAsync(CancellationToken cancellationToken)
        {
            DetectionCalls++;
            return Task.FromResult(DetectionResult);
        }

        protected override async Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo startInfo,
            string label,
            CancellationToken cancellationToken = default)
        {
            var command = new CommandInvocation(
                label,
                startInfo.FileName,
                startInfo.Arguments,
                startInfo.ArgumentList.ToArray(),
                startInfo.RedirectStandardOutput,
                startInfo.RedirectStandardError,
                startInfo.UseShellExecute);
            lock (Commands)
            {
                Commands.Add(command);
            }
            if (Hangs?.Invoke(command) == true)
            {
                // A docker client blocked on a stuck daemon returns only when it is killed on a cancel.
                return await new TaskCompletionSource<ProcessCommandResult>().Task.WaitAsync(cancellationToken);
            }
            if (OnCommandAsync is not null)
            {
                return await OnCommandAsync(command, cancellationToken);
            }
            if (CommandDelay > TimeSpan.Zero)
            {
                await Task.Delay(CommandDelay, cancellationToken);
            }
            return OnCommand?.Invoke(command) ?? ProcessResults.Dequeue();
        }
    }

    private sealed class FakeDockerNginxLogRotationService : NginxLogRotationService
    {
        private readonly string _fakeDockerPath;

        public FakeDockerNginxLogRotationService(
            ILogger<NginxLogRotationService> logger,
            IConfiguration configuration,
            ProcessManager processManager,
            TestPathResolver pathResolver,
            string fakeDockerPath)
            : base(logger, configuration, processManager, pathResolver, TimeProvider.System)
        {
            _fakeDockerPath = fakeDockerPath;
        }

        public bool ProbeHostWriters { get; set; }
        public bool ReplaceDockerLogs { get; set; }
        protected override bool CanProbeHostWriters => ProbeHostWriters;
        protected override bool CanReplaceDockerLogs => ReplaceDockerLogs;

        protected override Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo process,
            string label,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(process.FileName, "docker", StringComparison.Ordinal))
            {
                process.FileName = _fakeDockerPath;
            }

            return base.RunProcessAsync(process, label, cancellationToken);
        }
    }

    internal sealed class RealDetectionNginxLogRotationService : NginxLogRotationService
    {
        public RealDetectionNginxLogRotationService(
            ILogger<NginxLogRotationService> logger,
            IConfiguration configuration,
            ProcessManager processManager,
            TestPathResolver pathResolver,
            TimeProvider timeProvider)
            : base(logger, configuration, processManager, pathResolver, timeProvider)
        {
        }

        public string DockerPsOutput { get; set; } = string.Empty;
        public int NginxCheckExitCode { get; set; } = 1;
        public string NginxCheckOutput { get; set; } = string.Empty;
        public int HostProbeExitCode { get; set; } = 3;
        public string? HungContainer { get; init; }
        public string? HostWriterOutput { get; init; }
        public bool? ProbeHostWriters { get; init; }
        public bool HangDockerPs { get; set; }
        public bool ThrowOnNginxCheck { get; set; }

        protected override bool CanProbeHostWriters => ProbeHostWriters ?? base.CanProbeHostWriters;

        protected override Task<ProcessCommandResult> RunProcessAsync(
            ProcessStartInfo startInfo,
            string label,
            CancellationToken cancellationToken = default)
        {
            // Every exec into a container whose docker client is stuck hangs until it is killed.
            if ((HangDockerPs && label == "docker ps") ||
                (HungContainer is not null &&
                startInfo.Arguments.StartsWith($"exec {HungContainer} ", StringComparison.Ordinal)))
            {
                // A docker client blocked on a stuck daemon returns only when it is killed on a cancel.
                return new TaskCompletionSource<ProcessCommandResult>().Task.WaitAsync(cancellationToken);
            }

            if (ThrowOnNginxCheck && label == "docker exec nginx-check")
            {
                throw new InvalidOperationException("docker exec failed to start");
            }

            var result = label switch
            {
                "docker ps" => new ProcessCommandResult { ExitCode = 0, Output = DockerPsOutput },
                "host nginx writer identity" when HostWriterOutput is not null =>
                    new ProcessCommandResult { ExitCode = 0, Output = HostWriterOutput },
                "docker exec nginx-check" => new ProcessCommandResult { ExitCode = NginxCheckExitCode, Output = NginxCheckOutput },
                "host nginx signal probe" => new ProcessCommandResult { ExitCode = HostProbeExitCode },
                _ => new ProcessCommandResult { ExitCode = 0 }
            };

            return Task.FromResult(result);
        }
    }

    internal sealed class TestPathResolver(ILogger logger) : PathResolverBase(logger)
    {
        protected override string BasePath => Root;
        protected override string RustExecutableExtension => string.Empty;
        public bool DockerSocketAvailable { get; init; }
        public string Root { get; init; } = "/test";

        public override string ResolvePath(string relativePath) => relativePath;
        public override string NormalizePath(string path) => path;
        public override bool IsDockerSocketAvailable() => DockerSocketAvailable;
    }

    internal sealed record CommandInvocation(
        string Label,
        string FileName,
        string Arguments,
        string[] ArgumentList,
        bool RedirectStandardOutput,
        bool RedirectStandardError,
        bool UseShellExecute);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);
}
