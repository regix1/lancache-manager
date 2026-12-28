// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// On Windows dev environments, ensures a PostgreSQL Docker container is running
/// before the application attempts to connect. Starts existing stopped containers
/// or creates a new one if needed.
/// </summary>
public static class WindowsPostgresManager
{
    private const string ContainerName = "lancache-postgres";
    private const string PostgresImage = "postgres:16";
    private static readonly string[] _postgresAncestorFilters = [PostgresImage, "postgres"];
    private const int MaxWaitSeconds = 30;
    private static readonly TimeSpan _dockerCommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _dockerCreateTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Ensures PostgreSQL is reachable. On Windows, if not reachable, attempts to
    /// start or create a Docker container automatically.
    /// </summary>
    public static async Task EnsurePostgresRunningAsync(string connectionString, ILogger logger)
    {
        if (!OperatingSystemDetector.IsWindows)
            return;

        var connBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var host = connBuilder.Host ?? "localhost";
        var port = connBuilder.Port;

        // Already running - nothing to do
        if (await IsReachableAsync(host, port))
        {
            logger.LogInformation("PostgreSQL is already running on {Host}:{Port}", host, port);
            return;
        }

        logger.LogInformation("PostgreSQL not reachable on {Host}:{Port}, attempting to start via Docker...", host, port);

        if (!await IsDockerAvailableAsync(logger))
        {
            logger.LogError("Docker is not available. Please install Docker Desktop or start the Docker service.");
            return;
        }

        // Try starting the named container or one created from a PostgreSQL image
        bool? startOutcome = await TryStartContainerAsync(logger);
        if (startOutcome == true)
        {
            await WaitForReadyAsync(host, port, logger);
            return;
        }

        if (startOutcome is null)
        {
            return;
        }

        // No existing container found - create one
        logger.LogInformation("No existing PostgreSQL container found for port {Port}. Creating '{Container}' ...",
            port, ContainerName);

        await CreateContainerAsync(connBuilder, logger);
        await WaitForReadyAsync(host, port, logger);

        logger.LogInformation("PostgreSQL container '{Container}' is ready on {Host}:{Port}",
            ContainerName, host, port);
    }

    private static async Task<bool> IsReachableAsync(string host, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> IsDockerAvailableAsync(ILogger logger, CancellationToken cancellationToken = default)
    {
        try
        {
            // Docker Desktop answers in well under a second once its engine runs, but blocks while
            // it starts. 30 s matches the daemon clients' socket wait; past it startup continues.
            ProcessCommandResult? result = await RunBoundedDockerAsync(
                ["info", "--format", "{{.ServerVersion}}"],
                _dockerCommandTimeout,
                RunDockerAsync,
                logger,
                "checking Docker availability",
                cancellationToken);
            return result is { ExitCode: 0 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Docker check failed: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Looks for the well-known named container, then containers created from the configured
    /// PostgreSQL image or a generic postgres image. Returns <c>true</c> when an existing container
    /// is running or started, <c>false</c> when Docker confirmed no matching container exists, and
    /// <c>null</c> when a Docker inspect, list, or start command failed or timed out.
    /// </summary>
    internal static async Task<bool?> TryStartContainerAsync(
        ILogger logger,
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessCommandResult>>? runDocker = null,
        CancellationToken cancellationToken = default)
    {
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessCommandResult>> executeDocker = runDocker ?? RunDockerAsync;

        // First check for our named container
        ProcessCommandResult? inspect = await RunBoundedDockerAsync(
            ["inspect", "--format", "{{.State.Status}}", ContainerName],
            _dockerCommandTimeout,
            executeDocker,
            logger,
            $"inspecting PostgreSQL container '{ContainerName}'",
            cancellationToken);
        if (inspect is null)
        {
            return null;
        }

        if (inspect.ExitCode != 0)
        {
            if (!IndicatesContainerMissing(inspect.Error))
            {
                logger.LogError(
                    "Failed to inspect PostgreSQL container '{Container}' (exit code {ExitCode}): {Error}",
                    ContainerName, inspect.ExitCode, inspect.Error);
                return null;
            }
        }
        else
        {
            string status = inspect.Output.Trim();
            if (status == "running")
            {
                logger.LogInformation("Container '{Container}' is already running", ContainerName);
                return true;
            }

            logger.LogInformation("Starting existing container '{Container}' (was {Status})...", ContainerName, status);
            return await StartExistingContainerAsync(ContainerName, logger, executeDocker, cancellationToken);
        }

        // Search for any container created from the configured PostgreSQL image, then any postgres image variant
        foreach (string ancestor in _postgresAncestorFilters)
        {
            ProcessCommandResult? search = await RunBoundedDockerAsync(
                ["ps", "-a", "--filter", $"ancestor={ancestor}", "--format", "{{.Names}}"],
                _dockerCommandTimeout,
                executeDocker,
                logger,
                $"searching for existing PostgreSQL containers for image '{ancestor}'",
                cancellationToken);
            if (search is null)
            {
                return null;
            }

            if (search.ExitCode != 0)
            {
                logger.LogError(
                    "Failed to search for existing PostgreSQL containers for image '{Image}' (exit code {ExitCode}): {Error}",
                    ancestor, search.ExitCode, search.Error);
                return null;
            }

            if (!string.IsNullOrWhiteSpace(search.Output))
            {
                string containerName = search.Output.Trim().Split('\n')[0].Trim();
                logger.LogInformation("Found existing postgres container '{Container}', starting...", containerName);
                return await StartExistingContainerAsync(containerName, logger, executeDocker, cancellationToken);
            }
        }

        return false;
    }

    private static bool IndicatesContainerMissing(string error) =>
        error.Contains("No such object", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("No such container", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool?> StartExistingContainerAsync(
        string containerName,
        ILogger logger,
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessCommandResult>> executeDocker,
        CancellationToken cancellationToken)
    {
        ProcessCommandResult? start = await RunBoundedDockerAsync(
            ["start", containerName],
            _dockerCommandTimeout,
            executeDocker,
            logger,
            $"starting existing PostgreSQL container '{containerName}'",
            cancellationToken);
        if (start is null)
        {
            return null;
        }

        if (start.ExitCode != 0)
        {
            logger.LogError(
                "Failed to start existing PostgreSQL container '{Container}' (exit code {ExitCode}): {Error}",
                containerName, start.ExitCode, start.Error);
            return null;
        }

        return true;
    }

    internal static async Task CreateContainerAsync(
        NpgsqlConnectionStringBuilder conn,
        ILogger logger,
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessCommandResult>>? runDocker = null,
        CancellationToken cancellationToken = default)
    {
        string user = conn.Username ?? "lancache";
        string password = conn.Password ?? "lancache";
        string database = conn.Database ?? "lancache";
        int port = conn.Port;

        IReadOnlyList<string> arguments =
        [
            "run", "-d",
            "--name", ContainerName,
            "-e", $"POSTGRES_USER={user}",
            "-e", $"POSTGRES_PASSWORD={password}",
            "-e", $"POSTGRES_DB={database}",
            "-p", $"{port}:5432",
            "--restart", "unless-stopped",
            PostgresImage
        ];

        ProcessCommandResult? result = await RunBoundedDockerAsync(
            arguments,
            _dockerCreateTimeout,
            runDocker ?? RunDockerAsync,
            logger,
            $"creating PostgreSQL container '{ContainerName}'",
            cancellationToken);
        if (result is null)
        {
            throw new InvalidOperationException(
                $"Timed out creating PostgreSQL Docker container '{ContainerName}' after {_dockerCreateTimeout.TotalSeconds:0}s.");
        }

        if (result.ExitCode != 0)
        {
            // Docker can repeat an argument it refuses, and one of them holds the password
            string error = password.Length > 0
                ? result.Error.Replace(password, "***", StringComparison.Ordinal)
                : result.Error;
            logger.LogError("Failed to create PostgreSQL container: {Error}", error);
            throw new InvalidOperationException(
                $"Failed to create PostgreSQL Docker container. Exit code: {result.ExitCode}. Error: {error}");
        }

        logger.LogInformation("Created PostgreSQL container '{Container}'", ContainerName);
    }

    private static async Task<ProcessCommandResult?> RunBoundedDockerAsync(
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Func<IReadOnlyList<string>, CancellationToken, Task<ProcessCommandResult>> executeDocker,
        ILogger logger,
        string actionDescription,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await executeDocker(arguments, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "Timed out {Action} after {TimeoutSeconds:0}s",
                actionDescription,
                timeout.TotalSeconds);
            return null;
        }
    }

    private static async Task WaitForReadyAsync(string host, int port, ILogger logger)
    {
        logger.LogInformation("Waiting for PostgreSQL to accept connections on {Host}:{Port}...", host, port);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < MaxWaitSeconds)
        {
            if (await IsReachableAsync(host, port))
            {
                logger.LogInformation("PostgreSQL is accepting connections (took {Elapsed:F1}s)", sw.Elapsed.TotalSeconds);
                return;
            }

            await Task.Delay(500);
        }

        logger.LogWarning("PostgreSQL did not become reachable within {Seconds}s - migration may fail", MaxWaitSeconds);
    }

    private static async Task<ProcessCommandResult> RunDockerAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        var command = new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        return await new ProcessManager(NullLogger<ProcessManager>.Instance).RunAsync(command, cancellationToken: cancellationToken);
    }
}
