using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Extensions;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DatabaseUpgradePageTests
{
    private const string MarkerFileName = "database_upgrade_unfinished";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task RunningPageServesHealthApiHubsMetricsStaticFileAndPageAddressesAsync()
    {
        using PageWorkspace workspace = new(createWebRoot: true);
        CapturingLogger<DatabaseUpgradePage> logger = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        TaskCompletionSource reachedMigration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource hostStop = new();

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            async cancellationToken =>
            {
                reachedMigration.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        await reachedMigration.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string baseUrl = page.Urls.Single();
        using HttpClient client = new() { BaseAddress = new Uri(baseUrl) };

        HttpResponseMessage healthResponse = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        HealthResponse? health = JsonSerializer.Deserialize<HealthResponse>(
            await healthResponse.Content.ReadAsStringAsync(),
            _jsonOptions);
        Assert.NotNull(health);
        Assert.Equal("running", health.Status);
        Assert.False(health.SetupRequired);
        Assert.Equal("LancacheManager", health.Service);

        foreach ((HttpMethod method, string path) in new[]
        {
            (HttpMethod.Get, "/api/system/config"),
            (HttpMethod.Post, "/api/anything"),
            (HttpMethod.Get, "/hubs/notifications"),
            (HttpMethod.Post, "/hubs/notifications/negotiate")
        })
        {
            using HttpRequestMessage request = new(method, path);
            HttpResponseMessage response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using JsonDocument json = JsonDocument.Parse(body);
            Assert.False(json.RootElement.TryGetProperty("stageKey", out _));
            Assert.False(json.RootElement.TryGetProperty("context", out _));
            ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(body, _jsonOptions);
            Assert.NotNull(error);
            Assert.Equal(ErrorResponse.DatabaseUpgradeRunningCode, error.Code);
            Assert.Equal(string.Empty, error.Error);
            Assert.Null(error.StageKey);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, error.StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/health/extra")).StatusCode);

        HttpResponseMessage assetResponse = await client.GetAsync("/assets/app.js");
        Assert.Equal(HttpStatusCode.OK, assetResponse.StatusCode);
        Assert.Equal("console.log('upgrade-page');", await assetResponse.Content.ReadAsStringAsync());
        Assert.Equal("public, max-age=31536000, immutable", assetResponse.Headers.CacheControl?.ToString());

        HttpResponseMessage rootResponse = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, rootResponse.StatusCode);
        Assert.Contains("upgrade-index", await rootResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("no-store", rootResponse.Headers.CacheControl?.ToString(), StringComparison.Ordinal);

        HttpResponseMessage routeResponse = await client.GetAsync("/downloads");
        Assert.Equal(HttpStatusCode.OK, routeResponse.StatusCode);
        Assert.Equal("text/html", routeResponse.Content.Headers.ContentType?.MediaType);
        Assert.Contains("upgrade-index", await routeResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        StopPage(page);
        bool continued = await startupTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(continued);
        Assert.False(page.IsRunning);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task FailedPageServesReasonWithoutExceptionDetailsAndStaysUpUntilStopAsync()
    {
        using PageWorkspace workspace = new();
        CapturingLogger<DatabaseUpgradePage> logger = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        using CancellationTokenSource hostStop = new();
        PostgresException failure = new(
            "disk full on secret-host.internal",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.DiskFull);

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.FromException(failure),
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        string baseUrl = await WaitForPageUrlAsync(page);
        using HttpClient client = new() { BaseAddress = new Uri(baseUrl) };
        await WaitForHealthStatusAsync(client, "failed");

        Assert.False(startupTask.IsCompleted);

        foreach ((HttpMethod method, string path) in new[]
        {
            (HttpMethod.Get, "/api/system/config"),
            (HttpMethod.Post, "/hubs/notifications/negotiate")
        })
        {
            using HttpRequestMessage request = new(method, path);
            HttpResponseMessage response = await client.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain("secret-host.internal", body, StringComparison.Ordinal);
            Assert.DoesNotContain("disk full", body, StringComparison.OrdinalIgnoreCase);

            ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(body, _jsonOptions);
            Assert.NotNull(error);
            Assert.Equal(ErrorResponse.DatabaseUpgradeFailedCode, error.Code);
            Assert.Equal(DatabaseUpgradePage.OutOfSpaceKey, error.StageKey);
            Assert.Equal(string.Empty, error.Error);
            Assert.True(string.IsNullOrEmpty(error.Message), body);

            // A tab opened before the upgrade has no text for the stage key and prints this value instead.
            using JsonDocument json = JsonDocument.Parse(body);
            Assert.True(json.RootElement.TryGetProperty("context", out JsonElement context), body);
            Assert.Equal(
                """{"defaultValue":"The database upgrade did not finish. Reload this page to see the reason."}""",
                context.GetRawText());
        }

        StopPage(page);
        PostgresException thrown = await Assert.ThrowsAsync<PostgresException>(
            () => startupTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(failure, thrown);
        Assert.False(page.IsRunning);
        AssertPortIsFree(new Uri(baseUrl).Port);
    }

    [Fact]
    public async Task TimeoutFailureLogsThirtyMinuteCommandLimitAsync()
    {
        using PageWorkspace workspace = new();
        CapturingLogger<DatabaseUpgradePage> logger = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        using CancellationTokenSource hostStop = new();
        TimeoutException timeout = new("command timed out");

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.Zero,
            _ => Task.FromResult(true),
            _ => Task.FromException(timeout),
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        string baseUrl = await WaitForPageUrlAsync(page);
        using HttpClient client = new() { BaseAddress = new Uri(baseUrl) };
        await WaitForHealthStatusAsync(client, "failed");

        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Error
                && entry.Message.Contains("30 minutes", StringComparison.Ordinal)
                && ReferenceEquals(entry.Exception, timeout));

        HttpResponseMessage response = await client.GetAsync("/api/test");
        ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(
            await response.Content.ReadAsStringAsync(),
            _jsonOptions);
        Assert.NotNull(error);
        Assert.Equal(DatabaseUpgradePage.NoAnswerKey, error.StageKey);

        StopPage(page);
        await Assert.ThrowsAsync<TimeoutException>(() => startupTask.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(PostgresErrorCodes.DiskFull, false, DatabaseUpgradePage.OutOfSpaceKey)]
    [InlineData(PostgresErrorCodes.DiskFull, true, DatabaseUpgradePage.OutOfSpaceKey)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, false, DatabaseUpgradePage.NotAllowedKey)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, true, DatabaseUpgradePage.NotAllowedKey)]
    [InlineData(PostgresErrorCodes.AdminShutdown, false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.AdminShutdown, true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.CrashShutdown, false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.CrashShutdown, true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.CannotConnectNow, false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.CannotConnectNow, true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08000", false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08000", true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08003", false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08003", true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08006", false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("08006", true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData(PostgresErrorCodes.QueryCanceled, false, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData(PostgresErrorCodes.QueryCanceled, true, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData(PostgresErrorCodes.TooManyConnections, false, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData(PostgresErrorCodes.TooManyConnections, true, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData("42601", false, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData("42601", true, DatabaseUpgradePage.UnexpectedKey)]
    public void ReasonKeyMapsSqlStatesBareAndWrapped(string sqlState, bool wrapped, string expectedKey)
    {
        Exception exception = new PostgresException("failure", "ERROR", "ERROR", sqlState);
        if (wrapped)
        {
            exception = new RetryLimitExceededException("retries exhausted", exception);
        }

        Assert.Equal(expectedKey, DatabaseUpgradePage.ReasonKey(exception));
    }

    [Theory]
    [InlineData("npgsql", false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("npgsql", true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("timeout", false, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("timeout", true, DatabaseUpgradePage.NoAnswerKey)]
    [InlineData("other", false, DatabaseUpgradePage.UnexpectedKey)]
    [InlineData("other", true, DatabaseUpgradePage.UnexpectedKey)]
    public void ReasonKeyMapsNonSqlStateExceptionsBareAndWrapped(string kind, bool wrapped, string expectedKey)
    {
        Exception exception = kind switch
        {
            "npgsql" => new NpgsqlException("Cannot connect to database after migration"),
            "timeout" => new TimeoutException("timed out"),
            _ => new InvalidOperationException("unexpected")
        };

        if (wrapped)
        {
            exception = new RetryLimitExceededException("retries exhausted", exception);
        }

        Assert.Equal(expectedKey, DatabaseUpgradePage.ReasonKey(exception));
    }

    [Fact]
    public void ReasonKeyChecksInnerPostgresExceptionInsideNpgsqlException()
    {
        NpgsqlException exception = new(
            "outer",
            new PostgresException("full", "ERROR", "ERROR", PostgresErrorCodes.DiskFull));

        Assert.Equal(DatabaseUpgradePage.OutOfSpaceKey, DatabaseUpgradePage.ReasonKey(exception));
    }

    [Fact]
    public async Task WaitLoopRetriesClosedPortOnceAsync()
    {
        using PageWorkspace workspace = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        int attempts = 0;

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(false),
            _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new NpgsqlException("connection refused", new SocketException((int)SocketError.ConnectionRefused));
                }

                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(continued);
        Assert.Equal(2, attempts);
        Assert.False(page.IsRunning);
    }

    [Fact]
    public async Task WaitLoopRetriesBareTooManyConnectionsOnceAsync()
    {
        using PageWorkspace workspace = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        int attempts = 0;

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(false),
            _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new PostgresException("too many clients", "FATAL", "FATAL", PostgresErrorCodes.TooManyConnections);
                }

                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(continued);
        Assert.Equal(2, attempts);
        Assert.False(page.IsRunning);
    }

    [Fact]
    public async Task WaitLoopRetriesWrappedNoAnswerOnceAsync()
    {
        using PageWorkspace workspace = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        int attempts = 0;

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(false),
            _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new RetryLimitExceededException(
                        "retries exhausted",
                        new PostgresException("starting up", "FATAL", "FATAL", PostgresErrorCodes.CannotConnectNow));
                }

                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(continued);
        Assert.Equal(2, attempts);
        Assert.False(page.IsRunning);
    }

    [Fact]
    public async Task WaitLoopDoesNotWaitForBareDiskFullAsync()
    {
        using PageWorkspace workspace = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        int attempts = 0;

        await Assert.ThrowsAsync<PostgresException>(() => page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(false),
            _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new PostgresException("no space left", "ERROR", "ERROR", PostgresErrorCodes.DiskFull);
                }

                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task MarkerIsCreatedWithoutStateFolderAndDeletedAfterGoodStartAsync()
    {
        using PageWorkspace workspace = new();
        Assert.False(Directory.Exists(workspace.PathResolver.GetStateDirectory()));
        await using DatabaseUpgradePage firstPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        bool markerExistedDuringMigration = false;

        bool firstContinued = await firstPage.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ =>
            {
                markerExistedDuringMigration = File.Exists(workspace.MarkerPath);
                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(firstContinued);
        Assert.True(markerExistedDuringMigration);
        Assert.False(File.Exists(workspace.MarkerPath));
        await firstPage.ClosePageAsync();

        await using DatabaseUpgradePage secondPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        bool secondContinued = await secondPage.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(false),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(secondContinued);
        Assert.False(secondPage.IsRunning);
        Assert.False(File.Exists(workspace.MarkerPath));
    }

    [Fact]
    public async Task PostMigrationFailurePersistsAcrossRestartWithNoPendingMigrationsAsync()
    {
        using PageWorkspace workspace = new();
        using CancellationTokenSource hostStop = new();

        await using (DatabaseUpgradePage firstPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>()))
        {
            Task<bool> firstTask = firstPage.RunStartupDatabaseAsync(
                ["--urls=http://127.0.0.1:0"],
                TimeSpan.FromSeconds(10),
                _ => Task.FromResult(true),
                _ => Task.CompletedTask,
                () => Task.FromException(new InvalidOperationException("post-migration failure")),
                () => { },
                hostStop.Token);

            string firstUrl = await WaitForPageUrlAsync(firstPage);
            using HttpClient firstClient = new() { BaseAddress = new Uri(firstUrl) };
            await WaitForHealthStatusAsync(firstClient, "failed");
            Assert.True(File.Exists(workspace.MarkerPath));
            StopPage(firstPage);
            await Assert.ThrowsAsync<InvalidOperationException>(() => firstTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        await using (DatabaseUpgradePage secondPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>()))
        {
            Task<bool> secondTask = secondPage.RunStartupDatabaseAsync(
                ["--urls=http://127.0.0.1:0"],
                TimeSpan.FromSeconds(10),
                _ => Task.FromResult(false),
                _ => Task.CompletedTask,
                () => Task.FromException(new InvalidOperationException("post-migration failure again")),
                () => { },
                hostStop.Token);

            string secondUrl = await WaitForPageUrlAsync(secondPage);
            using HttpClient secondClient = new() { BaseAddress = new Uri(secondUrl) };
            await WaitForHealthStatusAsync(secondClient, "failed");
            ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(
                await (await secondClient.GetAsync("/api/test")).Content.ReadAsStringAsync(),
                _jsonOptions);
            Assert.NotNull(error);
            Assert.Equal(DatabaseUpgradePage.UnexpectedKey, error.StageKey);
            StopPage(secondPage);
            await Assert.ThrowsAsync<InvalidOperationException>(() => secondTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task DatabaseOutagePersistsAcrossRestartWhileDatabaseStaysDownAsync()
    {
        using PageWorkspace workspace = new();
        using CancellationTokenSource hostStop = new();

        await using (DatabaseUpgradePage firstPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>()))
        {
            Task<bool> firstTask = firstPage.RunStartupDatabaseAsync(
                ["--urls=http://127.0.0.1:0"],
                TimeSpan.Zero,
                _ => Task.FromResult(true),
                _ => Task.FromException(new RetryLimitExceededException(
                    "retries exhausted",
                    new PostgresException("starting up", "FATAL", "FATAL", PostgresErrorCodes.CannotConnectNow))),
                () => Task.CompletedTask,
                () => { },
                hostStop.Token);

            string firstUrl = await WaitForPageUrlAsync(firstPage);
            using HttpClient firstClient = new() { BaseAddress = new Uri(firstUrl) };
            await WaitForHealthStatusAsync(firstClient, "failed");
            Assert.True(File.Exists(workspace.MarkerPath));
            StopPage(firstPage);
            await Assert.ThrowsAsync<RetryLimitExceededException>(() => firstTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        await using (DatabaseUpgradePage secondPage = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>()))
        {
            Task<bool> secondTask = secondPage.RunStartupDatabaseAsync(
                ["--urls=http://127.0.0.1:0"],
                TimeSpan.Zero,
                _ => Task.FromException<bool>(new NpgsqlException("connection refused")),
                _ => Task.CompletedTask,
                () => Task.CompletedTask,
                () => { },
                hostStop.Token);

            string secondUrl = await WaitForPageUrlAsync(secondPage);
            using HttpClient secondClient = new() { BaseAddress = new Uri(secondUrl) };
            await WaitForHealthStatusAsync(secondClient, "failed");
            ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(
                await (await secondClient.GetAsync("/api/test")).Content.ReadAsStringAsync(),
                _jsonOptions);
            Assert.NotNull(error);
            Assert.Equal(DatabaseUpgradePage.NoAnswerKey, error.StageKey);
            StopPage(secondPage);
            await Assert.ThrowsAsync<NpgsqlException>(() => secondTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task BusyPortLogsOneWarningContinuesWorkAndDoesNotRequestStopAsync()
    {
        using PageWorkspace workspace = new();
        CapturingLogger<DatabaseUpgradePage> logger = new();
        using TcpListener occupied = new(IPAddress.Loopback, 0);
        occupied.Start();
        int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        using CancellationTokenSource hostStop = new();
        bool migrated = false;

        bool continued = await page.RunStartupDatabaseAsync(
            [$"--urls=http://127.0.0.1:{port}"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ =>
            {
                migrated = true;
                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(continued);
        Assert.True(migrated);
        Assert.False(page.IsRunning);
        Assert.False(page.StopRequested);
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task StartAsyncFreesPortPromptlyEvenWithHeldOpenRequestAsync()
    {
        using PageWorkspace workspace = new(createWebRoot: true, createLargeFile: true);
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.True(continued);
        int port = new Uri(page.Urls.Single()).Port;
        using TcpClient heldClient = await OpenHeldLargeFileRequestAsync(port);

        Stopwatch stopwatch = Stopwatch.StartNew();
        await page.StartAsync(hostStop.Token);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Closing the page took {stopwatch.Elapsed}");
        AssertPortIsFree(port);
    }

    [Fact]
    public async Task StopDuringUpgradeCancelsMigrationAndClosesPromptlyWithHeldOpenRequestAsync()
    {
        using PageWorkspace workspace = new(createWebRoot: true, createLargeFile: true);
        CapturingLogger<DatabaseUpgradePage> logger = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        TaskCompletionSource reachedMigration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool migrationCanceled = false;
        using CancellationTokenSource hostStop = new();

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            async cancellationToken =>
            {
                reachedMigration.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    migrationCanceled = true;
                    throw;
                }
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        await reachedMigration.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int port = new Uri(page.Urls.Single()).Port;
        using TcpClient heldClient = await OpenHeldLargeFileRequestAsync(port);

        Stopwatch stopwatch = Stopwatch.StartNew();
        StopPage(page);
        bool continued = await startupTask.WaitAsync(TimeSpan.FromSeconds(10));
        stopwatch.Stop();

        Assert.False(continued);
        Assert.True(migrationCanceled);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Stopping during upgrade took {stopwatch.Elapsed}");
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        AssertPortIsFree(port);
    }

    [Fact]
    public async Task NonCancelExceptionAfterStopIsTreatedAsStopAsync()
    {
        using PageWorkspace workspace = new();
        CapturingLogger<DatabaseUpgradePage> logger = new();
        await using DatabaseUpgradePage page = workspace.CreatePage(logger);
        using CancellationTokenSource hostStop = new();

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ =>
            {
                StopPage(page);
                throw new InvalidOperationException("connection dropped after stop");
            },
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        Assert.False(continued);
        Assert.False(page.IsRunning);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task StopWhileFailedEndsPromptlyWithHeldOpenRequestAsync()
    {
        using PageWorkspace workspace = new(createWebRoot: true, createLargeFile: true);
        await using DatabaseUpgradePage page = workspace.CreatePage(new CapturingLogger<DatabaseUpgradePage>());
        using CancellationTokenSource hostStop = new();
        PostgresException failure = new("permission denied", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege);

        Task<bool> startupTask = page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.FromException(failure),
            () => Task.CompletedTask,
            () => { },
            hostStop.Token);

        string baseUrl = await WaitForPageUrlAsync(page);
        using HttpClient client = new() { BaseAddress = new Uri(baseUrl) };
        await WaitForHealthStatusAsync(client, "failed");
        ErrorResponse? error = JsonSerializer.Deserialize<ErrorResponse>(
            await (await client.GetAsync("/api/test")).Content.ReadAsStringAsync(),
            _jsonOptions);
        Assert.NotNull(error);
        Assert.Equal(DatabaseUpgradePage.NotAllowedKey, error.StageKey);

        int port = new Uri(baseUrl).Port;
        using TcpClient heldClient = await OpenHeldLargeFileRequestAsync(port);

        Stopwatch stopwatch = Stopwatch.StartNew();
        StopPage(page);
        PostgresException thrown = await Assert.ThrowsAsync<PostgresException>(
            () => startupTask.WaitAsync(TimeSpan.FromSeconds(10)));
        stopwatch.Stop();

        Assert.Same(failure, thrown);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"Stopping while failed took {stopwatch.Elapsed}");
        AssertPortIsFree(port);
    }

    [Fact]
    public async Task StopBeforeAppStartPreventsEarlierHostedServicesFromStartingAsync()
    {
        using PageWorkspace workspace = new();
        RecordingHostedService earlierService = new();
        await using WebApplication app = workspace.BuildApp(earlierService);
        DatabaseUpgradePage page = app.Services.GetRequiredService<DatabaseUpgradePage>();
        using CancellationTokenSource hostStart = new();

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            () => { },
            app.Lifetime.ApplicationStopping);
        Assert.True(continued);
        int pagePort = new Uri(page.Urls.Single()).Port;

        Assert.False(await page.TryStopBeforeAppRunAsync(app.Lifetime.StopApplication));
        StopPage(page);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.StartAsync(hostStart.Token));
        await page.ClosePageAsync();

        Assert.False(earlierService.Started);
        Assert.Empty(app.Urls);
        AssertPortIsFree(pagePort);
    }

    [Fact]
    public async Task StopDuringEarlierServiceIgnoringTokenStillClosesPageAndSkipsListenerAsync()
    {
        using PageWorkspace workspace = new();
        RecordingHostedService earlierService = new();
        await using WebApplication app = workspace.BuildApp(earlierService);
        DatabaseUpgradePage page = app.Services.GetRequiredService<DatabaseUpgradePage>();
        earlierService.OnStart = () => StopPage(page);
        using CancellationTokenSource hostStart = new();

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            () => { },
            app.Lifetime.ApplicationStopping);
        Assert.True(continued);
        int pagePort = new Uri(page.Urls.Single()).Port;

        Assert.False(await page.TryStopBeforeAppRunAsync(app.Lifetime.StopApplication));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.StartAsync(hostStart.Token));

        Assert.True(earlierService.Started);
        Assert.False(page.IsRunning);
        Assert.Empty(app.Urls);
        AssertPortIsFree(pagePort);
    }

    [Fact]
    public async Task StartWithoutStopClosesPageAndLeavesAppAnsweringAsync()
    {
        using PageWorkspace workspace = new();
        RecordingHostedService earlierService = new();
        await using WebApplication app = workspace.BuildApp(earlierService);
        app.MapGet("/health", () => Results.Ok("app"));
        DatabaseUpgradePage page = app.Services.GetRequiredService<DatabaseUpgradePage>();
        using CancellationTokenSource hostStart = new();

        bool continued = await page.RunStartupDatabaseAsync(
            ["--urls=http://127.0.0.1:0"],
            TimeSpan.FromSeconds(10),
            _ => Task.FromResult(true),
            _ => Task.CompletedTask,
            () => Task.CompletedTask,
            () => { },
            app.Lifetime.ApplicationStopping);
        Assert.True(continued);
        // The app takes over the page's own address, so it can start only once the page has let go of the port.
        app.Urls.Add(page.Urls.Single());

        Assert.False(await page.TryStopBeforeAppRunAsync(app.Lifetime.StopApplication));
        await app.StartAsync(hostStart.Token);

        Assert.True(earlierService.Started);
        Assert.False(page.IsRunning);
        Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);

        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.Single()) };
        HttpResponseMessage response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"app\"", await response.Content.ReadAsStringAsync());

        await app.StopAsync(hostStart.Token);
    }

    [Fact]
    public async Task TestHostWithPendingMigrationsOpensNoPortAndWritesNoMarkerAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using AppDbContext context = new(fixture.ScratchOptions());
        string connection = context.Database.GetConnectionString()!;
        string root = Path.Combine(Path.GetTempPath(), $"lm-upgrade-test-host-{Guid.NewGuid():N}");
        string? previousUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        int freePort = FindFreePort();
        bool resetHookRan = false;
        bool markerExisted = false;
        bool portAnswered = false;

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://127.0.0.1:{freePort}");
            using EndpointAuthorizationHost host = new(
                databaseConnection: connection,
                temporaryRoot: root,
                testServices: services => services.AddScoped<AccountResetService>(sp =>
                {
                    resetHookRan = true;
                    markerExisted = File.Exists(Path.Combine(root, "data", "state", MarkerFileName));
                    using HttpClient probe = new();
                    using CancellationTokenSource probeTimeout = new();
                    probeTimeout.CancelAfter(TimeSpan.FromMilliseconds(500));
                    try
                    {
                        using HttpResponseMessage response = probe
                            .GetAsync($"http://127.0.0.1:{freePort}/health", probeTimeout.Token)
                            .GetAwaiter()
                            .GetResult();
                        portAnswered = true;
                    }
                    catch (HttpRequestException)
                    {
                        portAnswered = false;
                    }
                    catch (OperationCanceledException) when (probeTimeout.IsCancellationRequested)
                    {
                        portAnswered = false;
                    }

                    return new AccountResetService(
                        sp.GetRequiredService<AppDbContext>(),
                        sp,
                        sp.GetRequiredService<ILogger<AccountResetService>>());
                }));

            Assert.True(resetHookRan);
            Assert.False(markerExisted);
            Assert.False(portAnswered);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", previousUrls);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            await HistoryImportSource.DropSourceAsync(connection);
        }
    }

    private static void StopPage(DatabaseUpgradePage page) =>
        Assert.IsType<WebApplication>(CacheScanGateHarness.GetField(page, "_pageApp")).Lifetime.StopApplication();

    private static async Task<string> WaitForPageUrlAsync(DatabaseUpgradePage page)
    {
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => page.Urls.Count > 0);
        return page.Urls.First();
    }

    private static async Task WaitForHealthStatusAsync(HttpClient client, string expectedStatus)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                HttpResponseMessage response = await client.GetAsync("/health");
                if (response.IsSuccessStatusCode)
                {
                    HealthResponse? health = JsonSerializer.Deserialize<HealthResponse>(
                        await response.Content.ReadAsStringAsync(),
                        _jsonOptions);
                    if (health?.Status == expectedStatus)
                    {
                        return;
                    }
                }
            }
            catch (HttpRequestException)
            {
                // Listener may still be binding on the first poll.
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Health did not report '{expectedStatus}'.");
    }

    private static async Task<TcpClient> OpenHeldLargeFileRequestAsync(int port)
    {
        TcpClient client = new()
        {
            ReceiveBufferSize = 1024
        };
        await client.ConnectAsync(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes("GET /large.bin HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        await stream.WriteAsync(request);
        await stream.FlushAsync();

        byte[] firstByte = new byte[1];
        int read = await stream.ReadAsync(firstByte);
        Assert.Equal(1, read);
        return client;
    }

    private static int FindFreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void AssertPortIsFree(int port)
    {
        using TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    }

    internal sealed class RecordingHostedService : IHostedService
    {
        public bool Started { get; private set; }
        public Action? OnStart { get; set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            OnStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    internal sealed class PageWorkspace : IDisposable
    {
        public string Root { get; }
        public string WebRoot { get; }
        public AuthCredentialFormatTests.TempDirPathResolver PathResolver { get; }
        public string MarkerPath => Path.Combine(PathResolver.GetStateDirectory(), MarkerFileName);

        public PageWorkspace(bool createWebRoot = false, bool createLargeFile = false)
        {
            Root = Path.Combine(Path.GetTempPath(), $"lm-upgrade-page-{Guid.NewGuid():N}");
            WebRoot = Path.Combine(Root, "wwwroot");
            Directory.CreateDirectory(Root);
            if (createWebRoot)
            {
                string assetsDirectory = Path.Combine(WebRoot, "assets");
                Directory.CreateDirectory(assetsDirectory);
                File.WriteAllText(Path.Combine(WebRoot, "index.html"), "<html><body>upgrade-index</body></html>");
                File.WriteAllText(Path.Combine(assetsDirectory, "app.js"), "console.log('upgrade-page');");
                if (createLargeFile)
                {
                    byte[] chunk = new byte[1024 * 1024];
                    using FileStream stream = File.Create(Path.Combine(WebRoot, "large.bin"));
                    for (int index = 0; index < 32; index++)
                    {
                        stream.Write(chunk);
                    }
                }
            }

            PathResolver = new AuthCredentialFormatTests.TempDirPathResolver(Root);
        }

        public DatabaseUpgradePage CreatePage(ILogger<DatabaseUpgradePage> logger)
        {
            IWebHostEnvironment environment = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--hostBuilder:reloadConfigOnChange=false"],
                ContentRootPath = Root,
                WebRootPath = WebRoot,
                EnvironmentName = Environments.Production
            }).Environment;
            return new DatabaseUpgradePage(
                PathResolver,
                environment,
                logger,
                enabled: true);
        }

        public WebApplication BuildApp(RecordingHostedService earlierService)
        {
            WebApplicationBuilder appSetup = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = ["--urls=http://127.0.0.1:0"],
                ContentRootPath = Root,
                WebRootPath = WebRoot
            });
            appSetup.Logging.ClearProviders();
            appSetup.Services.AddSingleton<IPathResolver>(PathResolver);
            appSetup.Services.AddSingleton(earlierService);
            appSetup.Services.AddHostedService(sp =>
                sp.GetRequiredService<RecordingHostedService>());
            appSetup.Services.AddSingletonHostedService<DatabaseUpgradePage>();
            return appSetup.Build();
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Temp directory cleanup is best-effort.
            }
        }
    }
}
