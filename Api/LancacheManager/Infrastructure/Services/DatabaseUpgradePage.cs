// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// Serves the built web app, <c>/health</c>, and 503 answers for <c>/api</c> and <c>/hubs</c>
/// from a small web host while startup runs database migrations, then hands the listening port
/// back to the main web server when its turn comes as the last registered hosted service.
/// </summary>
internal sealed class DatabaseUpgradePage : IHostedService, IAsyncDisposable, IDisposable
{
    internal const string OutOfSpaceKey = "errors.databaseUpgrade.outOfSpace";
    internal const string NoAnswerKey = "errors.databaseUpgrade.noAnswer";
    internal const string NotAllowedKey = "errors.databaseUpgrade.notAllowed";
    internal const string UnexpectedKey = "errors.databaseUpgrade.unexpected";

    // A tab that was open before the update may have no text for the stage key. Its i18n call gets the answer's
    // context as options and prints defaultValue for a key it does not know. Today's page has a text for every key.
    private const string OldTabSentence =
        "The database upgrade did not finish. Reload this page to see the reason.";

    private const string MarkerFileName = "database_upgrade_unfinished";

    private static readonly TimeSpan _shutdownLimit = TimeSpan.FromSeconds(2);

    private readonly string _markerPath;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<DatabaseUpgradePage> _logger;
    private readonly bool _enabled;
    private readonly object _stateLock = new();

    private WebApplication? _pageApp;
    private bool _startAttempted;
    private OperationStatus _status = OperationStatus.Running;
    private string? _failureStageKey;
    private CancellationToken _fallbackStopToken;
    private CancellationTokenRegistration _appStopRegistration;

    public DatabaseUpgradePage(
        IPathResolver pathResolver,
        IWebHostEnvironment environment,
        ILogger<DatabaseUpgradePage> logger,
        IServer server)
        : this(pathResolver, environment, logger, IsKestrelServer(server))
    {
    }

    internal DatabaseUpgradePage(
        IPathResolver pathResolver,
        IWebHostEnvironment environment,
        ILogger<DatabaseUpgradePage> logger,
        bool enabled)
    {
        _markerPath = Path.Combine(pathResolver.GetStateDirectory(), MarkerFileName);
        _environment = environment;
        _logger = logger;
        _enabled = enabled;
    }

    public CancellationToken StopToken
    {
        get
        {
            WebApplication? pageApp;
            lock (_stateLock)
            {
                pageApp = _pageApp;
            }

            return pageApp is not null ? pageApp.Lifetime.ApplicationStopping : _fallbackStopToken;
        }
    }

    public bool StopRequested => StopToken.IsCancellationRequested;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _pageApp is not null;
            }
        }
    }

    internal IReadOnlyCollection<string> Urls
    {
        get
        {
            WebApplication? pageApp;
            lock (_stateLock)
            {
                pageApp = _pageApp;
            }

            return pageApp is not null ? pageApp.Urls.ToArray() : [];
        }
    }

    internal static StaticFileOptions CreateStaticFileOptions()
    {
        return new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                string path = context.Context.Request.Path.Value ?? string.Empty;
                IHeaderDictionary headers = context.Context.Response.Headers;
                if (path.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase) || path == "/" || path.EndsWith("/"))
                {
                    headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                    headers["Pragma"] = "no-cache";
                    headers["Expires"] = "0";
                }
                else if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
                {
                    headers["Cache-Control"] = "public, max-age=31536000, immutable";
                }
            }
        };
    }

    internal static string ReasonKey(Exception exception)
    {
        bool sawNpgsqlException = false;
        bool sawTimeout = false;

        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgresException)
            {
                return postgresException.SqlState switch
                {
                    PostgresErrorCodes.DiskFull => OutOfSpaceKey,
                    PostgresErrorCodes.InsufficientPrivilege => NotAllowedKey,
                    PostgresErrorCodes.AdminShutdown
                        or PostgresErrorCodes.CrashShutdown
                        or PostgresErrorCodes.CannotConnectNow => NoAnswerKey,
                    string sqlState when sqlState.StartsWith("08", StringComparison.Ordinal) => NoAnswerKey,
                    _ => UnexpectedKey
                };
            }

            if (current is NpgsqlException)
            {
                sawNpgsqlException = true;
            }
            else if (current is TimeoutException)
            {
                sawTimeout = true;
            }
        }

        return sawNpgsqlException || sawTimeout ? NoAnswerKey : UnexpectedKey;
    }

    internal static bool ShouldWaitForDatabase(Exception exception)
    {
        string reason = ReasonKey(exception);
        if (reason == NoAnswerKey)
        {
            return true;
        }

        return exception is NpgsqlException { IsTransient: true } && reason == UnexpectedKey;
    }

    internal async Task<bool> RunStartupDatabaseAsync(
        string[] args,
        TimeSpan databaseWaitLimit,
        Func<CancellationToken, Task<bool>> hasPendingMigrationsAsync,
        Func<CancellationToken, Task> migrateAsync,
        Func<Task> afterMigrateAsync,
        Action onWaiting,
        CancellationToken cancellationToken)
    {
        _fallbackStopToken = cancellationToken;
        if (_enabled && File.Exists(_markerPath))
        {
            await StartPageAsync(args, cancellationToken);
        }

        DateTime databaseWaitEnds = DateTime.UtcNow.Add(databaseWaitLimit);
        bool waitingLogged = false;

        try
        {
            while (true)
            {
                try
                {
                    if (await hasPendingMigrationsAsync(StopToken) && !IsRunning && _enabled && !_startAttempted)
                    {
                        WriteMarker();
                        await StartPageAsync(args, StopToken);
                    }

                    await migrateAsync(StopToken);
                    break;
                }
                catch (Exception ex) when (!StopRequested && DateTime.UtcNow < databaseWaitEnds && ShouldWaitForDatabase(ex))
                {
                    if (!waitingLogged)
                    {
                        onWaiting();
                        waitingLogged = true;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2), StopToken);
                }
            }

            await afterMigrateAsync();

            if (StopRequested)
            {
                _logger.LogInformation("Database startup stopped because shutdown was requested");
                await ClosePageAsync();
                return false;
            }

            DeleteMarker();
            return true;
        }
        catch (Exception ex)
        {
            if (StopRequested)
            {
                _logger.LogInformation("Database startup stopped because shutdown was requested");
                await ClosePageAsync();
                return false;
            }

            if (HasTimeout(ex))
            {
                _logger.LogError(ex, "Database initialization failed. One database command may take 30 minutes at most.");
            }
            else
            {
                _logger.LogError(ex, "Database initialization failed");
            }

            if (!IsRunning)
            {
                throw;
            }

            SetFailed(ReasonKey(ex));
            await WaitForStopAsync(StopToken);
            await ClosePageAsync();
            throw;
        }
    }

    internal async Task<bool> TryStopBeforeAppRunAsync(Action stopApplication)
    {
        if (!IsRunning)
        {
            return false;
        }

        if (StopRequested)
        {
            await ClosePageAsync();
            return true;
        }

        _appStopRegistration = StopToken.Register(stopApplication);
        return false;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = _appStopRegistration;
        _appStopRegistration = default;
        await registration.DisposeAsync();
        await ClosePageAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    internal async Task ClosePageAsync()
    {
        WebApplication? pageApp;
        lock (_stateLock)
        {
            pageApp = _pageApp;
            _pageApp = null;
        }

        if (pageApp is null)
        {
            return;
        }

        using CancellationTokenSource stopTimeout = new();
        stopTimeout.CancelAfter(_shutdownLimit);
        try
        {
            await pageApp.StopAsync(stopTimeout.Token);
        }
        catch (OperationCanceledException) when (stopTimeout.IsCancellationRequested)
        {
            _logger.LogWarning("Timed out waiting for open requests to finish while closing the database upgrade page");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while stopping the database upgrade page");
        }
        finally
        {
            await pageApp.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenRegistration registration = _appStopRegistration;
        _appStopRegistration = default;
        await registration.DisposeAsync();
        await ClosePageAsync();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task StartPageAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!_enabled || _startAttempted || IsRunning)
        {
            return;
        }

        _startAttempted = true;
        WebApplicationBuilder pageHost = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = _environment.ContentRootPath,
            WebRootPath = _environment.WebRootPath,
            EnvironmentName = _environment.EnvironmentName
        });
        pageHost.Logging.SetMinimumLevel(LogLevel.Warning);
        pageHost.Host.ConfigureHostOptions(options => options.ShutdownTimeout = _shutdownLimit);

        WebApplication pageApp = pageHost.Build();
        pageApp.UseDefaultFiles();
        pageApp.UseStaticFiles(CreateStaticFileOptions());
        // Match Program.cs order so UseDefaultFiles rewrites "/" before routing attaches MapFallback.
        pageApp.UseRouting();
        pageApp.MapGet("/health", () =>
        {
            OperationStatus status;
            lock (_stateLock)
            {
                status = _status;
            }

            return Results.Ok(new HealthResponse
            {
                Status = status.ToWireString(),
                SetupRequired = false,
                Timestamp = DateTime.UtcNow,
                Service = "LancacheManager",
                Version = Environment.GetEnvironmentVariable("LANCACHE_MANAGER_VERSION") ?? "dev"
            });
        }).AllowAnonymous();

        pageApp.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api") ||
                context.Request.Path.StartsWithSegments("/hubs"))
            {
                await WriteUnavailableAsync(context, pageApp.Lifetime.ApplicationStopping);
                return;
            }

            if (context.Request.Path.StartsWithSegments("/health") ||
                context.Request.Path.StartsWithSegments("/metrics"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string indexPath = Path.Combine(pageApp.Environment.WebRootPath ?? "wwwroot", "index.html");
            if (File.Exists(indexPath))
            {
                context.Response.ContentType = "text/html";
                await context.Response.SendFileAsync(indexPath, pageApp.Lifetime.ApplicationStopping);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync("index.html not found", pageApp.Lifetime.ApplicationStopping);
            }
        }).AllowAnonymous();

        CancellationToken pageStopping = pageApp.Lifetime.ApplicationStopping;
        try
        {
            await pageApp.StartAsync(cancellationToken);
            lock (_stateLock)
            {
                _pageApp = pageApp;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await pageApp.DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            // The page's host takes the process's stop signal until it is disposed, so a stop is
            // asked for after that. Nothing else in the process has seen it.
            await pageApp.DisposeAsync();
            if (pageStopping.IsCancellationRequested)
            {
                _fallbackStopToken = pageStopping;
                return;
            }

            _logger.LogWarning(ex, "Could not start the database upgrade page; continuing startup without it");
        }
    }

    private async Task WriteUnavailableAsync(HttpContext context, CancellationToken cancellationToken)
    {
        OperationStatus status;
        string? stageKey;
        lock (_stateLock)
        {
            status = _status;
            stageKey = _failureStageKey;
        }

        ErrorResponse response = status == OperationStatus.Failed
            ? new ErrorResponse
            {
                Code = ErrorResponse.DatabaseUpgradeFailedCode,
                StageKey = stageKey,
                Context = new Dictionary<string, object?> { ["defaultValue"] = OldTabSentence },
                StatusCode = StatusCodes.Status503ServiceUnavailable
            }
            : new ErrorResponse
            {
                Code = ErrorResponse.DatabaseUpgradeRunningCode,
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(response, GlobalExceptionMiddleware.ResponseJsonOptions, cancellationToken);
    }

    private void SetFailed(string reasonKey)
    {
        lock (_stateLock)
        {
            _failureStageKey = reasonKey;
            _status = OperationStatus.Failed;
        }
    }

    private void WriteMarker()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_markerPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(_markerPath, string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the unfinished database upgrade marker at {Path}", _markerPath);
        }
    }

    private void DeleteMarker()
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            if (File.Exists(_markerPath))
            {
                File.Delete(_markerPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete the unfinished database upgrade marker at {Path}", _markerPath);
        }
    }

    private static bool IsKestrelServer(IServer server)
    {
        return server.GetType().Assembly == typeof(KestrelServer).Assembly;
    }

    private static bool HasTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task WaitForStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown was requested while showing the failed upgrade page.
        }
    }
}
