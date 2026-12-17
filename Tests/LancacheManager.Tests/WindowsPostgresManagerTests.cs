using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that Docker inspect, list, and start failures return null (unknown/failed) instead of
/// false ("no existing container"), preventing duplicate container creation on Windows dev startup.
/// </summary>
public sealed class WindowsPostgresManagerTests
{
    [Fact]
    public async Task InspectDaemonFailureReturnsNullWithoutRunningPsAsync()
    {
        List<string> commands = [];
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                commands.Add(arguments);
                return Task.FromResult(new ProcessCommandResult
                {
                    ExitCode = 1,
                    Error = "permission denied while trying to connect to the Docker daemon socket"
                });
            });

        Assert.Null(outcome);
        Assert.Single(commands);
        Assert.StartsWith("inspect ", commands[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task InspectNoSuchObjectAndEmptyPsQueriesReturnsFalseAsync()
    {
        List<string> commands = [];
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                commands.Add(arguments);
                if (arguments.StartsWith("inspect ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error: No such object: lancache-postgres"
                    });
                }

                return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = string.Empty });
            });

        Assert.False(outcome);
        Assert.Equal(3, commands.Count);
        Assert.StartsWith("ps -a --filter ancestor=postgres:16", commands[1], StringComparison.Ordinal);
        Assert.StartsWith("ps -a --filter ancestor=postgres ", commands[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartFailureOnNamedContainerReturnsNullInsteadOfFalseAsync()
    {
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                if (arguments.StartsWith("inspect ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "exited\n" });
                }

                return Task.FromResult(new ProcessCommandResult
                {
                    ExitCode = 1,
                    Error = "Error response from daemon: port is already allocated"
                });
            });

        Assert.Null(outcome);
    }

    [Theory]
    [InlineData("postgres:16")]
    [InlineData("postgres")]
    public async Task PsFailureReturnsNullInsteadOfFalseAsync(string failingAncestor)
    {
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                if (arguments.StartsWith("inspect ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error: No such object: lancache-postgres"
                    });
                }

                if (arguments.Contains($"ancestor={failingAncestor} ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Cannot connect to the Docker daemon"
                    });
                }

                return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = string.Empty });
            });

        Assert.Null(outcome);
    }

    [Theory]
    [InlineData("postgres:16")]
    [InlineData("postgres")]
    public async Task StartFailureOnAncestorMatchReturnsNullInsteadOfFalseAsync(string matchedAncestor)
    {
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                if (arguments.StartsWith("inspect ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error: No such object: lancache-postgres"
                    });
                }

                if (arguments.Contains($"ancestor={matchedAncestor} ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "pg-existing\n" });
                }

                if (arguments.StartsWith("start ", StringComparison.Ordinal))
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error response from daemon: failed to start container"
                    });
                }

                return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = string.Empty });
            });

        Assert.Null(outcome);
    }

    [Fact]
    public async Task StartSuccessOnStoppedNamedContainerReturnsTrueAsync()
    {
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) => arguments.StartsWith("inspect ", StringComparison.Ordinal)
                ? Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "exited\n" })
                : Task.FromResult(new ProcessCommandResult { ExitCode = 0 }));

        Assert.True(outcome);
    }

    [Fact]
    public async Task CallerCancellationPropagatesAsOperationCanceledExceptionAsync()
    {
        using var callerCancel = new CancellationTokenSource();
        callerCancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WindowsPostgresManager.TryStartContainerAsync(
                NullLogger.Instance,
                (_, cancellationToken) => Task.FromCanceled<ProcessCommandResult>(cancellationToken),
                callerCancel.Token));
    }
}
