using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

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
        List<IReadOnlyList<string>> commands = [];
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
        Assert.Equal(["inspect", "--format", "{{.State.Status}}", "lancache-postgres"], commands[0]);
    }

    [Fact]
    public async Task InspectNoSuchObjectAndEmptyPsQueriesReturnsFalseAsync()
    {
        List<IReadOnlyList<string>> commands = [];
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                commands.Add(arguments);
                if (arguments[0] == "inspect")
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
        Assert.Equal(["ps", "-a", "--filter", "ancestor=postgres:16", "--format", "{{.Names}}"], commands[1]);
        Assert.Equal(["ps", "-a", "--filter", "ancestor=postgres", "--format", "{{.Names}}"], commands[2]);
    }

    [Fact]
    public async Task StartFailureOnNamedContainerReturnsNullInsteadOfFalseAsync()
    {
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                if (arguments[0] == "inspect")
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
                if (arguments[0] == "inspect")
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error: No such object: lancache-postgres"
                    });
                }

                if (arguments.Contains($"ancestor={failingAncestor}"))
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
                if (arguments[0] == "inspect")
                {
                    return Task.FromResult(new ProcessCommandResult
                    {
                        ExitCode = 1,
                        Error = "Error: No such object: lancache-postgres"
                    });
                }

                if (arguments.Contains($"ancestor={matchedAncestor}"))
                {
                    return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "pg-existing\n" });
                }

                if (arguments[0] == "start")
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
        List<IReadOnlyList<string>> commands = [];
        bool? outcome = await WindowsPostgresManager.TryStartContainerAsync(
            NullLogger.Instance,
            (arguments, _) =>
            {
                commands.Add(arguments);
                return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "exited\n" });
            });

        Assert.True(outcome);
        Assert.Equal(["start", "lancache-postgres"], commands[1]);
    }

    [Theory]
    [InlineData("lancache", "secret", "lancache")]
    [InlineData("my \"user", "pass 'word\" x", "data \"base")]
    public async Task CreateHandsEachValueToDockerAsOneArgumentAsync(string user, string password, string database)
    {
        List<IReadOnlyList<string>> commands = [];
        var connection = new NpgsqlConnectionStringBuilder
        {
            Username = user,
            Password = password,
            Database = database,
            Port = 5433
        };

        await WindowsPostgresManager.CreateContainerAsync(
            connection,
            NullLogger.Instance,
            (arguments, _) =>
            {
                commands.Add(arguments);
                return Task.FromResult(new ProcessCommandResult { ExitCode = 0 });
            });

        Assert.Equal(
            [
                "run", "-d",
                "--name", "lancache-postgres",
                "-e", $"POSTGRES_USER={user}",
                "-e", $"POSTGRES_PASSWORD={password}",
                "-e", $"POSTGRES_DB={database}",
                "-p", "5433:5432",
                "--restart", "unless-stopped",
                "postgres:16"
            ],
            Assert.Single(commands));
    }

    [Fact]
    public async Task CreateFailureKeepsThePasswordOutOfTheLogAndTheErrorAsync()
    {
        const string password = "pass 'word\" x";
        var logger = new CapturingLogger<WindowsPostgresManagerTests>();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WindowsPostgresManager.CreateContainerAsync(
                new NpgsqlConnectionStringBuilder { Password = password },
                logger,
                (_, _) => Task.FromResult(new ProcessCommandResult
                {
                    ExitCode = 125,
                    Error = $"docker: invalid argument POSTGRES_PASSWORD={password}: refused"
                })));

        Assert.DoesNotContain(password, error.Message, StringComparison.Ordinal);
        Assert.Contains("refused", error.Message, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("refused", StringComparison.Ordinal));
        LogAssertions.AssertNoTokenLeak(logger.Entries, password);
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
