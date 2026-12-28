// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Win32.SafeHandles;

namespace LancacheManager.Infrastructure.Services;

internal sealed class NginxReopenHintJsonConverter : JsonStringEnumConverter<NginxReopenHint>
{
    public NginxReopenHintJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

internal sealed class NginxReopenRequirementJsonConverter : JsonStringEnumConverter<NginxReopenRequirement>
{
    public NginxReopenRequirementJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

internal sealed class NginxReopenStatusJsonConverter : JsonStringEnumConverter<NginxReopenStatus>
{
    public NginxReopenStatusJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

/// <summary>
/// Service to signal nginx to reopen log files after log manipulation operations
/// This prevents containerized and bare-metal nginx from losing access to rewritten logs
/// </summary>
public class NginxLogRotationService
{
    private static readonly TimeSpan _bareMetalWarningThrottle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _availabilityCacheTtl = TimeSpan.FromSeconds(30);
    // Bounds how long a cold config request waits on the background writer scan before answering
    // check-on-action; a slower scan updates open pages through SignalR once it finishes.
    private static readonly TimeSpan _coldAdvisoryWait = TimeSpan.FromMilliseconds(750);
    // One docker exec ... kill -USR1 normally returns within a second; 30 s lets a slow daemon
    // finish and stops a hung one from holding the log lock and every job waiting behind it.
    private static readonly TimeSpan _writerSignalTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions _inspectJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string HostPidVisibleMarker = "nginx-pid-visible";
    private const string NginxCheckFoundMarker = "nginx-binary-found";
    private const string NginxCheckMissingMarker = "nginx-binary-missing";
    private const string WriterIdentityCheckedMarker = "nginx-master-scan-ok";
    private const string WriterOwnershipMatchedMarker = "nginx-pid-owned";
    private const int HostPidNotVisibleExitCode = 3;
    private const string NoNginxContainerFoundError = "No container with nginx found";
    private const string InspectFormatTemplate =
        "{\"Id\":{{json .Id}},\"Name\":{{json .Name}},\"Mounts\":{{json .Mounts}}}";
    private const string WindowsDockerUnsupportedMessage =
        "This manager cannot safely change logs held by a Docker writer while running natively on Windows. Run the manager in a Linux environment with the same log mounts, or use a static log source.";
    private const string HostNginxPidExpression =
        "$(cat /run/nginx.pid 2>/dev/null || cat /var/run/nginx.pid 2>/dev/null || " +
        "pgrep -f 'nginx[:] master' | head -1)";

    private readonly ILogger<NginxLogRotationService> _logger;
    private readonly IConfiguration _configuration;
    private readonly ProcessManager _processManager;
    private readonly IPathResolver _pathResolver;
    private readonly TimeProvider _timeProvider;
    private readonly ISignalRNotificationService? _notifications;
    private readonly object _bareMetalWarningLock = new();
    private readonly object _availabilityCacheLock = new();
    private readonly SemaphoreSlim _availabilityProbeLock = new(1, 1);
    private readonly object _datasourceAvailabilityLock = new();
    private readonly Dictionary<string, DatasourceAvailabilityCacheEntry> _datasourceAvailability =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _datasourceAvailabilityRefreshes =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastBareMetalWarning;
    private AvailabilityCacheEntry? _availability;

    protected virtual bool CanProbeHostWriters => OperatingSystem.IsLinux();
    // A manager running in a container maps the logs from its own container; without that mapping a host path cannot be
    // matched to a writer's bind mount.
    protected virtual bool ManagerRunsInContainer =>
        bool.TryParse(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), out var inContainer) && inContainer;
    protected virtual bool CanReplaceDockerLogs => !OperatingSystem.IsWindows();

    // Notifications are optional so the unit tests that construct the service directly keep
    // compiling; at runtime the DI container always supplies the registered singleton.
    public NginxLogRotationService(
        ILogger<NginxLogRotationService> logger,
        IConfiguration configuration,
        ProcessManager processManager,
        IPathResolver pathResolver,
        ISignalRNotificationService? notifications = null)
        : this(logger, configuration, processManager, pathResolver, TimeProvider.System, notifications)
    {
    }

    // Notifications are optional so the unit tests that construct the service directly keep
    // compiling; at runtime the DI container always supplies the registered singleton.
    internal NginxLogRotationService(
        ILogger<NginxLogRotationService> logger,
        IConfiguration configuration,
        ProcessManager processManager,
        IPathResolver pathResolver,
        TimeProvider timeProvider,
        ISignalRNotificationService? notifications = null)
    {
        _logger = logger;
        _configuration = configuration;
        _processManager = processManager;
        _pathResolver = pathResolver;
        _timeProvider = timeProvider;
        _notifications = notifications;
    }

    /// <summary>
    /// Returns whether either reopen path is currently usable, checking the container path first
    /// and then the host signal path. The combined result is cached briefly because probing may
    /// spawn processes.
    /// </summary>
    /// <returns>
    /// False both when neither reopen path is usable and when the probe itself failed. Both mean
    /// we must not promise a reopen, so the caller takes the same branch.
    /// </returns>
    public async Task<bool> CanReopenNginxAsync()
    {
        try
        {
            return (await GetCachedAvailabilityAsync()).Available;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Nginx reopen availability check failed");
            return false;
        }
    }

    /// <summary>
    /// Returns non-exclusive advisory evidence for one actual datasource. This method never opens
    /// deny-write handles, acquires leases, signals a writer, or waits for a writer to release a file.
    /// </summary>
    public async Task<NginxReopenAvailability> GetNginxReopenAvailabilityAsync(
        ResolvedDatasource datasource,
        CancellationToken cancellationToken = default)
    {
        string datasourceName = datasource.Name;
        if (TryGetCachedDatasourceAvailability(datasourceName, out DatasourceAvailabilityCacheEntry? cached, out bool isFresh))
        {
            if (!isFresh)
            {
                _ = EnsureDatasourceAvailabilityRefresh(datasource, prelistedPaths: null);
            }

            return cached.Availability;
        }

        Task? refreshTask;
        lock (_datasourceAvailabilityLock)
        {
            _datasourceAvailabilityRefreshes.TryGetValue(datasourceName, out refreshTask);
        }

        if (refreshTask is null)
        {
            IReadOnlyList<string>? paths = null;
            try
            {
                paths = await LogMount.AskAsync(() => GetAffectedLogPaths(datasource), datasource.LogPath, cancellationToken);
            }
            // A log mount that does not answer ends the request with its own reason, after one wait.
            catch (Exception error) when (error is not OperationCanceledException and not ServiceUnavailableException)
            {
                _logger.LogDebug(error, "Datasource nginx writer advisory could not be resolved");
            }

            if (TryGetCachedDatasourceAvailability(datasourceName, out DatasourceAvailabilityCacheEntry? stored, out bool storedFresh) && storedFresh)
            {
                return stored.Availability;
            }

            refreshTask = EnsureDatasourceAvailabilityRefresh(datasource, paths);
        }

        try
        {
            // Wait in wall-clock time so tests with a manual TimeProvider do not block here.
            await refreshTask.WaitAsync(_coldAdvisoryWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            // The background refresh continues and notifies open pages if its answer differs.
        }

        if (TryGetCachedDatasourceAvailability(datasourceName, out DatasourceAvailabilityCacheEntry? resolved, out _))
        {
            return resolved.Availability;
        }

        return ColdCheckOnActionAvailability();
    }

    private static NginxReopenAvailability ColdCheckOnActionAvailability() =>
        new(
            false,
            NginxReopenHint.None,
            NginxReopenRequirement.Unknown,
            NginxWriterProbe.CanCheckOnAction);

    private bool IsFresh(DateTimeOffset checkedAt) =>
        _timeProvider.GetUtcNow() - checkedAt < _availabilityCacheTtl;

    private List<string> ReadConfiguredContainerNames() =>
        _configuration.GetValue<string>("NginxLogRotation:ContainerName")
            ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(containerName => !string.Equals(containerName, "auto", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string>();

    private Task EnsureDatasourceAvailabilityRefresh(
        ResolvedDatasource datasource,
        IReadOnlyList<string>? prelistedPaths)
    {
        string datasourceName = datasource.Name;
        lock (_datasourceAvailabilityLock)
        {
            if (_datasourceAvailabilityRefreshes.TryGetValue(datasourceName, out Task? existing))
            {
                return existing;
            }

            // Task.Run schedules on the thread pool so the refresh cannot finish synchronously
            // inside this lock and run its finally block before the dictionary entry is stored.
            Task refreshTask = Task.Run(() => RefreshDatasourceAvailabilityAsync(datasource, prelistedPaths));
            _datasourceAvailabilityRefreshes[datasourceName] = refreshTask;
            return refreshTask;
        }
    }

    private async Task RefreshDatasourceAvailabilityAsync(
        ResolvedDatasource datasource,
        IReadOnlyList<string>? prelistedPaths)
    {
        string datasourceName = datasource.Name;
        try
        {
            IReadOnlyList<string> paths = prelistedPaths
                ?? await LogMount.AskAsync(() => GetAffectedLogPaths(datasource), datasource.LogPath, CancellationToken.None);
            NginxReopenAvailability availability;
            if (paths.Count > 0)
            {
                List<NginxWriterIdentity> writers = (await ResolveWritersAsync(paths, CancellationToken.None))
                    .SelectMany(pair => pair.Value)
                    .DistinctBy(writer => (writer.Kind, writer.Name, writer.ProcessId, writer.StartIdentity))
                    .ToList();
                if (writers.Any(writer => writer.Kind == NginxWriterKind.Docker) &&
                    !CanReplaceDockerLogs)
                {
                    availability = new NginxReopenAvailability(
                        false,
                        NginxReopenHint.UseLinuxManager,
                        NginxReopenRequirement.Required,
                        CheckOnAction: false);
                }
                else if (writers.Count > 0)
                {
                    availability = new NginxReopenAvailability(
                        true,
                        NginxReopenHint.None,
                        NginxReopenRequirement.Required,
                        NginxWriterProbe.CanCheckOnAction);
                }
                else
                {
                    availability = await GetFallbackAvailabilityAsync(datasource);
                }
            }
            else
            {
                availability = await GetFallbackAvailabilityAsync(datasource);
            }

            await StoreDatasourceAvailability(datasourceName, availability);
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Datasource nginx writer advisory could not be resolved");
            NginxReopenAvailability availability;
            if (TryGetCachedDatasourceAvailability(datasourceName, out DatasourceAvailabilityCacheEntry? previous, out _))
            {
                // Keep the earlier stored answer on refresh failure and refresh its TTL.
                availability = previous.Availability;
            }
            else
            {
                try
                {
                    availability = await GetFallbackAvailabilityAsync(datasource);
                }
                catch (Exception fallbackError)
                {
                    _logger.LogDebug(fallbackError, "Datasource nginx fallback availability could not be resolved");
                    availability = ColdCheckOnActionAvailability();
                }
            }

            await StoreDatasourceAvailability(datasourceName, availability);
        }
        finally
        {
            lock (_datasourceAvailabilityLock)
            {
                _datasourceAvailabilityRefreshes.Remove(datasourceName);
            }
        }
    }

    private async Task<NginxReopenAvailability> GetFallbackAvailabilityAsync(ResolvedDatasource datasource)
    {
        AvailabilityDetection detection = await GetCachedAvailabilityAsync();
        if (detection.Available)
        {
            return new NginxReopenAvailability(
                true,
                NginxReopenHint.None,
                NginxReopenRequirement.Required,
                NginxWriterProbe.CanCheckOnAction);
        }

        bool checkOnAction = NginxWriterProbe.CanCheckOnAction
            && await LogMount.AskAsync(() => Directory.Exists(datasource.LogPath), datasource.LogPath, CancellationToken.None);
        return new NginxReopenAvailability(
            false,
            checkOnAction ? NginxReopenHint.None : detection.DetectedHint ?? NginxReopenHint.MountDockerSocket,
            NginxReopenRequirement.Unknown,
            checkOnAction);
    }

    private bool TryGetCachedDatasourceAvailability(
        string datasourceName,
        [NotNullWhen(true)] out DatasourceAvailabilityCacheEntry? entry,
        out bool isFresh)
    {
        lock (_datasourceAvailabilityLock)
        {
            if (_datasourceAvailability.TryGetValue(datasourceName, out DatasourceAvailabilityCacheEntry? cached))
            {
                entry = cached;
                isFresh = IsFresh(cached.CheckedAt);
                return true;
            }
        }

        entry = null;
        isFresh = false;
        return false;
    }

    private Task StoreDatasourceAvailability(
        string datasourceName,
        NginxReopenAvailability availability)
    {
        bool changed;
        lock (_datasourceAvailabilityLock)
        {
            NginxReopenAvailability previous = _datasourceAvailability.TryGetValue(
                datasourceName,
                out DatasourceAvailabilityCacheEntry? existing)
                ? existing.Availability
                : ColdCheckOnActionAvailability();
            _datasourceAvailability[datasourceName] = new DatasourceAvailabilityCacheEntry(
                availability,
                _timeProvider.GetUtcNow());
            changed = previous != availability;
        }

        return changed && _notifications is not null
            ? _notifications.NotifyAllAsync(SignalREvents.NginxReopenAvailabilityChanged)
            : Task.CompletedTask;
    }

    private async Task<AvailabilityDetection> GetCachedAvailabilityAsync()
    {
        if (TryGetCachedAvailability(out AvailabilityDetection cached))
        {
            return cached;
        }

        await _availabilityProbeLock.WaitAsync();
        try
        {
            if (TryGetCachedAvailability(out cached))
            {
                return cached;
            }

            AvailabilityDetection detection = AvailabilityDetection.Unavailable();
            bool failed = false;
            try
            {
                if (_configuration.GetValue<bool>("NginxLogRotation:Enabled", false))
                {
                    (detection, failed) = await DetectAvailabilityAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Nginx reopen availability detection failed");
                failed = true;
            }

            lock (_availabilityCacheLock)
            {
                if (failed && _availability is not null)
                {
                    detection = _availability.Detection;
                }

                _availability = new AvailabilityCacheEntry(detection, _timeProvider.GetUtcNow());
            }

            return detection;
        }
        finally
        {
            _availabilityProbeLock.Release();
        }
    }

    private bool TryGetCachedAvailability(out AvailabilityDetection detection)
    {
        lock (_availabilityCacheLock)
        {
            if (_availability is not null && IsFresh(_availability.CheckedAt))
            {
                detection = _availability.Detection;
                return true;
            }
        }

        detection = AvailabilityDetection.Unavailable();
        return false;
    }

    private async Task<(AvailabilityDetection Detection, bool Failed)> DetectAvailabilityAsync()
    {
        bool probeThrew = false;
        DockerProbeResult dockerProbe;
        try
        {
            dockerProbe = await ProbeDockerReopenAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Nginx reopen availability probe failed for Docker");
            dockerProbe = DockerProbeResult.Unknown;
            probeThrew = true;
        }

        if (dockerProbe.Available)
        {
            return (AvailabilityDetection.AvailableResult, false);
        }

        HostProbeResult hostProbe;
        try
        {
            hostProbe = await ProbeHostSignalAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Nginx reopen availability probe failed for host nginx");
            hostProbe = HostProbeResult.Unknown;
            probeThrew = true;
        }

        if (hostProbe.Available)
        {
            return (AvailabilityDetection.AvailableResult, false);
        }

        bool probeFailed = probeThrew ||
            dockerProbe.Failure == DockerProbeFailure.Unknown ||
            hostProbe.Failure == HostProbeFailure.Unknown;

        if (hostProbe.Failure == HostProbeFailure.SignalDenied)
        {
            return (AvailabilityDetection.Unavailable(NginxReopenHint.GrantSignalPrivilege), probeFailed);
        }

        if (dockerProbe.Failure == DockerProbeFailure.NoNginxContainer &&
            hostProbe.Failure == HostProbeFailure.PidNotVisible)
        {
            return (AvailabilityDetection.Unavailable(NginxReopenHint.EnablePidHost), probeFailed);
        }

        return (AvailabilityDetection.Unavailable(), probeFailed);
    }

    private async Task<DockerProbeResult> ProbeDockerReopenAsync()
    {
        if (!_pathResolver.IsDockerSocketAvailable())
        {
            return new DockerProbeResult(false, DockerProbeFailure.SocketMissing);
        }

        List<string> containers = ReadConfiguredContainerNames();
        if (containers.Count > 0)
        {
            foreach (string configuredName in containers)
            {
                (bool? hasNginx, _) = await ContainerHasNginxAsync(configuredName, CancellationToken.None);
                if (hasNginx is null)
                {
                    return DockerProbeResult.Unknown;
                }

                if (hasNginx == false)
                {
                    return new DockerProbeResult(false, DockerProbeFailure.NoNginxContainer);
                }
            }

            return DockerProbeResult.AvailableResult;
        }

        (string? containerName, string? error) = await FindMonolithicContainerAsync(CancellationToken.None);
        if (!string.IsNullOrWhiteSpace(containerName))
        {
            // A detected container counts as available even when its nginx check did not answer (a sole LANCache-named
            // container stays the target for that reason); the reopen itself then names the timeout. A configured container in
            // that state answers Unknown above, which the page also offers as check-on-action.
            return DockerProbeResult.AvailableResult;
        }

        if (string.Equals(error, NoNginxContainerFoundError, StringComparison.Ordinal))
        {
            return new DockerProbeResult(false, DockerProbeFailure.NoNginxContainer);
        }

        if (error?.Contains("Docker socket", StringComparison.OrdinalIgnoreCase) == true)
        {
            return new DockerProbeResult(false, DockerProbeFailure.SocketMissing);
        }

        return DockerProbeResult.Unknown;
    }

    private async Task<HostProbeResult> ProbeHostSignalAsync()
    {
        ProcessCommandResult result = await RunLimitedAsync(
            CreateHostProbeStartInfo(),
            "host nginx signal probe",
            CancellationToken.None);
        if (result.TimedOut)
        {
            return new HostProbeResult(false, HostProbeFailure.Unknown);
        }

        if (result.ExitCode == 0)
        {
            return HostProbeResult.AvailableResult;
        }

        if (result.ExitCode == HostPidNotVisibleExitCode ||
            string.IsNullOrWhiteSpace(result.Error) ||
            result.Error.Contains("no process", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("No such process", StringComparison.OrdinalIgnoreCase))
        {
            return new HostProbeResult(false, HostProbeFailure.PidNotVisible);
        }

        if (IndicatesSignalPermissionDenied(result.Error))
        {
            return new HostProbeResult(false, HostProbeFailure.SignalDenied);
        }

        return HostProbeResult.Unknown;
    }

    private static bool IndicatesSignalPermissionDenied(string error) =>
        error.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> GetAffectedLogPaths(ResolvedDatasource datasource)
    {
        datasource.RefreshLogSources();
        if (!Directory.Exists(datasource.LogPath))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateFiles(datasource.LogPath, "*", SearchOption.TopDirectoryOnly)
            .Where(path => LogSourceLayout.LogicalStem(Path.GetFileName(path)) is not null)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public Task<NginxReopenCheck> PrepareReopenCheckAsync(
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyList<string> affectedPaths,
        bool expectsPublication,
        CancellationToken cancellationToken = default) =>
        PrepareReopenCheckAsync(datasources, affectedPaths, expectsPublication, childReadsCheck: true, cancellationToken);

    /// <summary>
    /// Prepares the check of the writers of <paramref name="affectedPaths"/>. Without a child that gets it through
    /// <see cref="AttachPublicationCheck"/> no file is written, so the check also works on a full disk.
    /// </summary>
    public async Task<NginxReopenCheck> PrepareReopenCheckAsync(
        IReadOnlyList<ResolvedDatasource> datasources,
        IReadOnlyList<string> affectedPaths,
        bool expectsPublication,
        bool childReadsCheck,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var canonicalNames = datasources.Select(datasource => datasource.Name).Distinct(
            StringComparer.OrdinalIgnoreCase).ToList();
        // Every caller prepares one datasource. Its log folder is the one the bounded reads below name, so a
        // stalled mount ends the step with the mount's reason instead of holding the log lock.
        var logDirectory = datasources[0].LogPath;
        var existingPaths = await LogMount.AskAsync(
            () => affectedPaths
                .Where(File.Exists)
                .Select(Path.GetFullPath)
                .Distinct(OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList(),
            logDirectory,
            cancellationToken);
        if (existingPaths.Count == 0 && !expectsPublication)
        {
            return new NginxReopenCheck(
                canonicalNames,
                existingPaths,
                new Dictionary<string, NginxFileIdentity>(),
                Array.Empty<NginxWriterIdentity>(),
                NginxReopenRequirement.NotRequired,
                Array.Empty<NginxHeldProof>(),
                null,
                null,
                expectsPublication);
        }

        // With no log file there is no writer to find. A child that publishes still gets a check, one that
        // binds no file, so it refuses any log file that appears before it scans the folder.
        var writersByPath = existingPaths.Count == 0
            ? new Dictionary<string, IReadOnlyList<NginxWriterIdentity>>()
            : await ResolveWritersAsync(existingPaths, cancellationToken);
        var writers = existingPaths
            .SelectMany(path => writersByPath[path])
            .DistinctBy(writer => (writer.Kind, writer.Name, writer.ProcessId, writer.StartIdentity))
            .ToList();
        if (!CanReplaceDockerLogs && writers.Any(writer => writer.Kind == NginxWriterKind.Docker))
        {
            throw new ValidationException(WindowsDockerUnsupportedMessage)
            {
                StageKey = "errors.logs.windowsDockerUnsupported"
            };
        }
        IReadOnlyList<NginxHeldProof> proofs = Array.Empty<NginxHeldProof>();
        var uncoveredPaths = existingPaths
            .Where(path => writersByPath[path].Count == 0)
            .ToList();
        if (uncoveredPaths.Count > 0)
        {
            // The proof opens the logs on the mount, so the open starts inside the wait: a request refused or
            // canceled before the wait starts no open, and one that gives up later leaves its open recorded as
            // still running. The proof such an open takes after the wait gave up is released here, since no
            // step will hold it.
            var acquired = new TaskCompletionSource<(bool Acquired, IReadOnlyList<NginxHeldProof> Proofs, string? Error)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            (bool Acquired, IReadOnlyList<NginxHeldProof> Proofs, string? Error) acquisition;
            try
            {
                acquisition = await LogMount.AwaitAsync(
                    () =>
                    {
                        var acquiredNow = NginxWriterProbe.TryAcquire(uncoveredPaths, out var held, out var heldError);
                        acquired.SetResult((acquiredNow, held, heldError));
                        return acquired.Task;
                    },
                    logDirectory,
                    cancellationToken);
            }
            catch (Exception gaveUp) when (gaveUp is ServiceUnavailableException or OperationCanceledException)
            {
                _ = acquired.Task.ContinueWith(
                    late =>
                    {
                        foreach (NginxHeldProof proof in late.Result.Proofs)
                        {
                            try
                            {
                                proof.Dispose();
                            }
                            catch (Exception releaseError)
                            {
                                _logger.LogWarning(
                                    releaseError,
                                    "Could not release late no-writer proof for '{Path}'",
                                    proof.Path);
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion,
                    TaskScheduler.Default);
                throw;
            }
            if (!acquisition.Acquired)
            {
                throw new InvalidOperationException(
                    $"Could not prove that the selected logs have no active writer: {acquisition.Error}");
            }
            proofs = acquisition.Proofs;
        }

        string? checkPath = null;
        string? resultPath = null;
        try
        {
            var pathComparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var proofIdentities = proofs.ToDictionary(
                proof => proof.Path,
                proof => proof.Identity,
                pathComparer);
            // When a later step here fails, the garbage collector closes these handles: a read the mount still holds
            // could add one while a loop walks them.
            var keptLogs = new Dictionary<string, NginxKeptLog>(pathComparer);
            NginxFileIdentity KeepOpen(string path)
            {
                SafeFileHandle log = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                keptLogs[path] = new NginxKeptLog(path, log);
                return NginxWriterProbe.ReadIdentity(log);
            }

            var identities = await LogMount.AskAsync(
                () => existingPaths.ToDictionary(
                    path => path,
                    path => proofIdentities.TryGetValue(path, out var identity)
                        ? identity
                        : expectsPublication
                            ? KeepOpen(path)
                            : NginxWriterProbe.ReadIdentity(path),
                    pathComparer),
                logDirectory,
                cancellationToken);
            if (childReadsCheck)
            {
                var operationsDirectory = _pathResolver.GetOperationsDirectory();
                Directory.CreateDirectory(operationsDirectory);
                var token = Guid.NewGuid().ToString("N");
                checkPath = Path.Combine(operationsDirectory, $"nginx_log_check_{token}.json");
                resultPath = Path.Combine(operationsDirectory, $"nginx_log_result_{token}.json");
                await WritePublicationCheckAsync(checkPath, identities, cancellationToken);
            }

            return new NginxReopenCheck(
                canonicalNames,
                existingPaths,
                identities,
                writers,
                writers.Count > 0 ? NginxReopenRequirement.Required : NginxReopenRequirement.NotRequired,
                proofs,
                checkPath,
                resultPath,
                expectsPublication)
            {
                KeptLogs = keptLogs
            };
        }
        catch
        {
            foreach (NginxHeldProof proof in proofs)
            {
                try
                {
                    proof.Dispose();
                }
                catch (Exception releaseError)
                {
                    _logger.LogWarning(
                        releaseError,
                        "Could not release no-writer proof for '{Path}'",
                        proof.Path);
                }
            }
            foreach (string? path in new[]
            {
                checkPath,
                checkPath is null ? null : checkPath + ".new",
                resultPath,
                resultPath is null ? null : resultPath + ".new"
            })
            {
                if (!string.IsNullOrEmpty(path))
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception deleteError)
                    {
                        _logger.LogWarning(
                            deleteError,
                            "Could not delete reopen check file '{Path}'",
                            path);
                    }
                }
            }
            throw;
        }
    }

    public void ValidateReopenCheck(NginxReopenCheck check)
    {
        foreach (var proof in check.Proofs)
        {
            if (!proof.Validate())
            {
                throw new InvalidOperationException($"The held no-writer proof is no longer valid for '{proof.Path}'");
            }
        }
        foreach (var pair in check.OriginalIdentities)
        {
            if (!File.Exists(pair.Key) || NginxWriterProbe.ReadIdentity(pair.Key) != pair.Value)
            {
                throw new InvalidOperationException($"The selected log identity changed before launch: '{pair.Key}'");
            }
        }
    }

    public static void AttachPublicationCheck(NginxReopenCheck check, ProcessStartInfo process)
    {
        if (check.CheckPath is null || check.ResultPath is null)
        {
            return;
        }

        process.Environment["LANCACHE_LOG_CHECK"] = check.CheckPath;
        process.Environment["LANCACHE_LOG_RESULT"] = check.ResultPath;
    }

    public async Task<LogRotationResult> CompleteReopenCheckAsync(
        NginxReopenCheck check,
        bool physicalChange,
        CancellationToken cancellationToken = default)
    {
        if (!physicalChange && check.Requirement == NginxReopenRequirement.NotRequired)
        {
            return LogRotationResult.NotRequired();
        }

        string? completionError = null;
        if (physicalChange && check.Proofs.Any(proof => !proof.Validate()))
        {
            completionError = "The no-writer proof changed while the logs were being updated";
        }

        NginxPublicationResult? publication = null;
        if (physicalChange && completionError is null && check.ExpectsPublication)
        {
            try
            {
                publication = await ReadPublicationResultAsync(check, cancellationToken);
                if (!publication.Success)
                {
                    completionError = "The log child reported an incomplete publication";
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                completionError = error.Message;
            }
        }

        if (check.Requirement == NginxReopenRequirement.NotRequired)
        {
            return completionError is null
                ? LogRotationResult.NotRequired()
                : LogRotationResult.Failed(
                    completionError,
                    NginxReopenRequirement.NotRequired,
                    partialPhysicalEffects: physicalChange);
        }

        // Also after a missing or refused result: nginx writes on into each log the child replaced, however it ended.
        IReadOnlyList<NginxPublicationRecord> noted = await ReadReplacedLogsAsync(check, cancellationToken);
        var replacedLogs = new List<NginxKeptLog>();
        foreach (NginxPublicationRecord record in (publication?.Files ?? []).Concat(noted))
        {
            if (record is { Changed: true, ReadBytes: { } readBytes } &&
                check.KeptLogs.Remove(Path.GetFullPath(record.TargetPath), out NginxKeptLog? log))
            {
                log.Copied = readBytes;
                replacedLogs.Add(log);
            }
        }

        await CopyLateLinesAsync(replacedLogs);
        List<string> failures = await SignalWritersAsync(check.Writers, cancellationToken);
        // Not awaited: the caller holds the log lock, and the live import must not wait for nginx's last lines.
        _ = FinishLateLinesAsync(replacedLogs);
        if (failures.Count > 0)
        {
            return LogRotationResult.Failed(
                string.Join("; ", failures),
                NginxReopenRequirement.Required,
                partialPhysicalEffects: physicalChange);
        }

        return completionError is null
            ? LogRotationResult.Succeeded()
            : LogRotationResult.Failed(
                completionError,
                NginxReopenRequirement.Required,
                partialPhysicalEffects: physicalChange);
    }

    /// <summary>
    /// Copies what nginx wrote into the old files into the logs under their names. A log whose copy fails or does not
    /// end in time leaves <paramref name="logs"/>: its lines may be partly added, or be added still, so a second copy
    /// could store them twice.
    /// </summary>
    private async Task CopyLateLinesAsync(List<NginxKeptLog> logs)
    {
        foreach (NginxKeptLog log in logs.ToList())
        {
            try
            {
                await LogMount.AskAsync(
                    () =>
                    {
                        log.CopyLateLines();
                        return true;
                    },
                    Path.GetDirectoryName(log.Path)!,
                    CancellationToken.None);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ServiceUnavailableException)
            {
                logs.Remove(log);
                log.Dispose();
                _logger.LogWarning(
                    error,
                    "Requests nginx logged while '{Path}' was rewritten could not be added to it",
                    log.Path);
            }
        }
    }

    // The signal only asks nginx to reopen: each worker first writes the lines it holds back, up to 5 seconds of them,
    // into the old file. Ten seconds also cover a worker that is busy on the disk.
    private async Task FinishLateLinesAsync(List<NginxKeptLog> logs)
    {
        for (int copy = 0; copy < 10 && logs.Count > 0; copy++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider);
            await CopyLateLinesAsync(logs);
        }

        foreach (NginxKeptLog log in logs)
        {
            log.Dispose();
        }
    }

    private async Task WritePublicationCheckAsync(
        string checkPath,
        IReadOnlyDictionary<string, NginxFileIdentity> identities,
        CancellationToken cancellationToken)
    {
        var check = new NginxPublicationCheckFile(
            Valid: true,
            identities.Select(pair => new NginxPublicationExpectation(pair.Key, pair.Value)).ToList());
        var temporaryPath = checkPath + ".new";
        await File.WriteAllTextAsync(
            temporaryPath,
            JsonSerializer.Serialize(check, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            cancellationToken);
        File.Move(temporaryPath, checkPath, overwrite: true);
    }

    internal static async Task<NginxPublicationResult> ReadPublicationResultAsync(
        NginxReopenCheck check,
        CancellationToken cancellationToken)
    {
        if (check.ResultPath is null || !File.Exists(check.ResultPath))
        {
            throw new InvalidDataException("The log child did not publish its identity result");
        }

        await using var stream = File.OpenRead(check.ResultPath);
        var result = await JsonSerializer.DeserializeAsync<NginxPublicationResult>(
            stream,
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            cancellationToken) ?? throw new InvalidDataException("The log child result was empty");
        if (result.Files.Count != check.AffectedPaths.Count)
        {
            throw new InvalidDataException("The log child result did not cover every selected file");
        }

        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var records = result.Files.ToDictionary(record => Path.GetFullPath(record.TargetPath), comparer);
        foreach (var path in check.AffectedPaths)
        {
            if (!records.TryGetValue(path, out var record) ||
                !check.OriginalIdentities.TryGetValue(path, out var original) ||
                record.OriginalIdentity != original)
            {
                throw new InvalidDataException($"The log child result did not match '{path}'");
            }

            if (record.Changed && !record.Deleted &&
                (record.TemporaryIdentity is null ||
                 record.PublishedIdentity != record.TemporaryIdentity ||
                 record.PublishedIdentity == original))
            {
                throw new InvalidDataException($"The log child reported an invalid publication for '{path}'");
            }
            if (!record.Changed && record.PublishedIdentity != original)
            {
                throw new InvalidDataException($"The unchanged log identity did not match '{path}'");
            }
            // The one read on the log mount here, made after the child published and while the log lock is held:
            // a mount that does not answer fails the check instead of holding the lock.
            if (record.Deleted && await LogMount.AskAsync(() => File.Exists(path), Path.GetDirectoryName(path)!, cancellationToken))
            {
                throw new InvalidDataException($"The deleted log still exists at '{path}'");
            }
        }

        return result;
    }

    /// <summary>
    /// The logs the child noted as replaced or deleted. Each note stands for itself, so one that cannot be used costs
    /// only its own log.
    /// </summary>
    private async Task<IReadOnlyList<NginxPublicationRecord>> ReadReplacedLogsAsync(
        NginxReopenCheck check,
        CancellationToken cancellationToken)
    {
        var replaced = new List<NginxPublicationRecord>();
        if (check.ReplacedLogsPath is not { } path || !File.Exists(path))
        {
            return replaced;
        }

        string[] notes;
        try
        {
            notes = await File.ReadAllLinesAsync(path, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // nginx still has to reopen its logs.
            _logger.LogWarning(error, "Could not read which logs the log child replaced from '{Path}'", path);
            return replaced;
        }

        // Each note starts with a line break, so the first line is empty.
        foreach (string note in notes.Where(note => note.Length > 0))
        {
            try
            {
                NginxPublicationRecord? record = JsonSerializer.Deserialize<NginxPublicationRecord>(
                    note,
                    JsonSerializerOptions.Web);
                if (record is not null &&
                    check.OriginalIdentities.TryGetValue(Path.GetFullPath(record.TargetPath), out NginxFileIdentity? original) &&
                    record.OriginalIdentity == original)
                {
                    replaced.Add(record);
                }
            }
            catch (JsonException error)
            {
                // A killed child or a full disk can leave half a note.
                _logger.LogWarning(error, "Left out an incomplete note of a replaced log in '{Path}'", path);
            }
        }

        return replaced;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<NginxWriterIdentity>>> ResolveWritersAsync(
        IReadOnlyList<string> affectedPaths,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var writers = affectedPaths.ToDictionary(
            path => path,
            _ => new List<NginxWriterIdentity>(),
            pathComparer);
        var discoveryErrors = affectedPaths.ToDictionary(
            path => path,
            _ => new List<string>(),
            pathComparer);
        // Logs a container that did not answer could write: their step fails even when another writer was found,
        // because the writer nobody signals would keep writing to the replaced file.
        var unanswered = affectedPaths.ToDictionary(path => path, _ => new List<string>(), pathComparer);
        if (_pathResolver.IsDockerSocketAvailable())
        {
            List<string> configured = ReadConfiguredContainerNames();

            ProcessCommandResult listed = await RunLimitedAsync(
                CreateDockerStartInfo("ps --filter status=running --format \"{{.Names}}\""),
                "docker nginx writer list",
                cancellationToken);
            var running = new List<string>();
            if (listed.ExitCode == 0)
            {
                running = listed.Output
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
            else
            {
                string failure = BuildDockerCommandFailure("docker nginx writer list", listed);
                foreach (string path in affectedPaths)
                {
                    discoveryErrors[path].Add(failure);
                    if (listed.TimedOut && configured.Count > 0)
                    {
                        foreach (string configuredName in configured)
                        {
                            unanswered[path].Add($"Container '{configuredName}': {listed.Error}");
                        }
                    }
                }
            }

            List<string> names = configured.Count == 0 ? running : configured;
            List<string> inspectionNames = running
                .Concat(configured)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var mounts = new Dictionary<string, IReadOnlyList<(string Source, string Destination)>>(StringComparer.Ordinal);
            var inspectedIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var timedOutInspections = new List<(string Name, string Error)>();
            if (inspectionNames.Count > 0 && !listed.TimedOut)
            {
                // Inspect every candidate container in one docker process instead of spawning one per container.
                ProcessCommandResult inspect = await RunLimitedAsync(
                    CreateMountInspectionProcess(inspectionNames),
                    "docker nginx mount inspection",
                    cancellationToken);
                if (inspect.TimedOut)
                {
                    if (inspectionNames.Count == 1)
                    {
                        timedOutInspections.Add((inspectionNames[0], inspect.Error));
                    }
                    else
                    {
                        // Batch inspect timed out: inspect each container on its own concurrently so one hung
                        // container does not block or mask the mounts of the remaining containers.
                        Task<ProcessCommandResult>[] perNameTasks = inspectionNames
                            .Select(name => RunLimitedAsync(
                                CreateMountInspectionProcess(new[] { name }),
                                "docker nginx mount inspection",
                                cancellationToken))
                            .ToArray();
                        ProcessCommandResult[] perNameResults = await Task.WhenAll(perNameTasks);
                        for (int index = 0; index < inspectionNames.Count; index++)
                        {
                            string name = inspectionNames[index];
                            ProcessCommandResult single = perNameResults[index];
                            if (single.TimedOut)
                            {
                                timedOutInspections.Add((name, single.Error));
                            }
                            else
                            {
                                ReadMountInspection(
                                    single,
                                    new[] { name },
                                    affectedPaths,
                                    mounts,
                                    inspectedIds,
                                    discoveryErrors);
                            }
                        }
                    }
                }
                else
                {
                    ReadMountInspection(
                        inspect,
                        inspectionNames,
                        affectedPaths,
                        mounts,
                        inspectedIds,
                        discoveryErrors);
                }
            }

            Dictionary<string, string?> hostPaths = affectedPaths.ToDictionary(path => path, _ => (string?)null, pathComparer);
            bool managerMappingUnknown = false;
            if (CanProbeHostWriters)
            {
                var localNamespace = new ProcessStartInfo
                {
                    FileName = "sh",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                localNamespace.ArgumentList.Add("-c");
                localNamespace.ArgumentList.Add("readlink /proc/self/ns/mnt");
                ProcessCommandResult local = await RunLimitedAsync(localNamespace, "host mount namespace", cancellationToken);
                string currentNamespace = local.Output.Trim();
                bool namespaceNumber = currentNamespace.Length > 6 &&
                    currentNamespace.StartsWith("mnt:[", StringComparison.Ordinal) &&
                    currentNamespace.EndsWith(']') &&
                    ulong.TryParse(currentNamespace.AsSpan(5, currentNamespace.Length - 6), out _);
                if (local.ExitCode != 0 || !namespaceNumber)
                {
                    string failure = BuildDockerCommandFailure("host mount namespace", local);
                    foreach (string path in affectedPaths)
                    {
                        discoveryErrors[path].Add(failure);
                    }
                }
                else
                {
                    var namespaceCandidates = new List<(string Name, IReadOnlyList<(string Source, string Destination)> Mounts, List<string> RelevantPaths)>();
                    foreach (KeyValuePair<string, IReadOnlyList<(string Source, string Destination)>> entry in mounts)
                    {
                        List<string> relevantPaths = affectedPaths
                            .Where(path => entry.Value.Any(mount =>
                                IsWithinMount(path, mount.Destination, comparison)))
                            .ToList();
                        if (relevantPaths.Count > 0)
                        {
                            namespaceCandidates.Add((entry.Key, entry.Value, relevantPaths));
                        }
                    }

                    Task<ProcessCommandResult>[] namespaceTasks = namespaceCandidates
                        .Select(candidateEntry =>
                        {
                            ProcessStartInfo process = CreateDockerStartInfo(string.Empty);
                            process.ArgumentList.Add("exec");
                            process.ArgumentList.Add(candidateEntry.Name);
                            process.ArgumentList.Add("sh");
                            process.ArgumentList.Add("-c");
                            process.ArgumentList.Add("readlink /proc/self/ns/mnt");
                            return RunLimitedAsync(process, "docker manager mount namespace", cancellationToken);
                        })
                        .ToArray();
                    ProcessCommandResult[] namespaceResults = await Task.WhenAll(namespaceTasks);

                    bool managerFound = false;
                    for (int index = 0; index < namespaceCandidates.Count; index++)
                    {
                        (string name, IReadOnlyList<(string Source, string Destination)> containerMounts, List<string> relevantPaths) = namespaceCandidates[index];
                        ProcessCommandResult candidate = namespaceResults[index];
                        string candidateNamespace = candidate.Output.Trim();
                        bool candidateNumber = candidateNamespace.Length > 6 &&
                            candidateNamespace.StartsWith("mnt:[", StringComparison.Ordinal) &&
                            candidateNamespace.EndsWith(']') &&
                            ulong.TryParse(candidateNamespace.AsSpan(5, candidateNamespace.Length - 6), out _);
                        if (candidate.TimedOut)
                        {
                            // This may be the manager's own container: without its mapping a writer matched by host
                            // path could be missed, so the logs it mounts are not replaced.
                            foreach (string path in relevantPaths)
                            {
                                unanswered[path].Add($"Container '{name}': {candidate.Error}");
                            }
                            continue;
                        }
                        if (candidate.ExitCode != 0 || !candidateNumber)
                        {
                            string failure = BuildDockerCommandFailure($"docker manager mount namespace for '{name}'", candidate);
                            foreach (string path in relevantPaths)
                            {
                                discoveryErrors[path].Add(failure);
                            }
                            continue;
                        }
                        if (!string.Equals(candidateNamespace, currentNamespace, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        managerFound = true;
                        foreach (string path in relevantPaths)
                        {
                            (string Source, string Destination) mount = containerMounts
                                .Where(item => IsWithinMount(path, item.Destination, comparison))
                                .OrderByDescending(item => item.Destination.Replace('\\', '/').TrimEnd('/').Length)
                                .FirstOrDefault();
                            string? mapped = MapPath(path, mount.Destination, mount.Source);
                            if (mapped is null)
                            {
                                continue;
                            }
                            if (hostPaths[path] is { } existing &&
                                !string.Equals(existing, mapped, comparison))
                            {
                                throw new InvalidOperationException(
                                    $"Conflicting manager mount mappings were found for '{path}'");
                            }
                            hostPaths[path] = mapped;
                        }
                    }

                    if (!managerFound)
                    {
                        foreach (string path in affectedPaths)
                        {
                            hostPaths[path] = path;
                        }
                        managerMappingUnknown = ManagerRunsInContainer;
                    }
                }
            }
            else
            {
                foreach (string path in affectedPaths)
                {
                    hostPaths[path] = path;
                }
            }

            if (timedOutInspections.Count > 0)
            {
                ProcessCommandResult mountList = await RunLimitedAsync(
                    CreateDockerStartInfo("ps --no-trunc --filter status=running --format \"{{.Names}}|{{.Mounts}}\""),
                    "docker nginx mount list",
                    cancellationToken);
                foreach ((string name, string error) in timedOutInspections)
                {
                    // Each entry is a bind mount's host source or a named volume's name.
                    List<string>? entries = mountList.ExitCode == 0
                        ? mountList.Output
                            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(line => line.Split('|', 2, StringSplitOptions.TrimEntries))
                            // With --no-trunc Docker joins every name a container has, its link aliases included.
                            .Where(parts => parts.Length == 2 && parts[0].Split(',').Contains(name, StringComparer.Ordinal))
                            .SelectMany(parts => parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            .ToList()
                        : null;
                    foreach (string path in affectedPaths)
                    {
                        // A configured writer, any container while Docker cannot list mounts, or any container while the manager's
                        // own mapping is unknown may write every log; a listed container otherwise only the logs under its
                        // mounts, so an unrelated one that hangs never stops a step.
                        bool mayWrite = configured.Contains(name, StringComparer.Ordinal) || entries is null || managerMappingUnknown ||
                            entries.Any(entry => Path.IsPathRooted(entry)
                                ? IsWithinMount(path, entry, comparison) ||
                                  (hostPaths[path] is { } hostPath && IsWithinMount(hostPath, entry, comparison))
                                : mounts.Values.SelectMany(known => known).Any(mount =>
                                    mount.Source.Replace('\\', '/').Contains($"/volumes/{entry}/", comparison) &&
                                    (IsWithinMount(path, mount.Destination, comparison) ||
                                     IsWithinMount(path, mount.Source, comparison))));
                        if (mayWrite)
                        {
                            unanswered[path].Add($"Container '{name}': {error}");
                        }
                    }
                }
            }

            var writerCandidates = new List<(string Name, bool IsConfigured, IReadOnlyList<(string Source, string Destination)> Mounts, List<string> CoveredPaths)>();
            foreach (string container in names)
            {
                string? matchedKey = mounts.ContainsKey(container)
                    ? container
                    : mounts.Keys.FirstOrDefault(inspectedContainer =>
                        MatchesInspectedContainer(
                            container,
                            inspectedContainer,
                            inspectedIds.GetValueOrDefault(inspectedContainer)));
                if (matchedKey is null)
                {
                    continue;
                }

                IReadOnlyList<(string Source, string Destination)> containerMounts = mounts[matchedKey];
                bool isConfigured = configured.Contains(container, StringComparer.Ordinal);
                List<string> coveredPaths = affectedPaths
                    .Where(path => containerMounts.Any(mount =>
                        IsWithinMount(path, mount.Source, comparison) ||
                        IsWithinMount(path, mount.Destination, comparison) ||
                        (hostPaths[path] is { } hostPath && IsWithinMount(hostPath, mount.Source, comparison))))
                    .ToList();
                // Skip containers whose mounts do not cover any selected log path so unrelated containers never incur docker exec.
                if (!isConfigured && coveredPaths.Count == 0)
                {
                    continue;
                }

                writerCandidates.Add((container, isConfigured, containerMounts, coveredPaths));
            }

            Task<(Exception? Failure, string? IdentityTimeout, List<(string Path, NginxWriterIdentity? MatchedWriter, string? TimeoutError, List<string> DiscoveryErrors)> PathResults)>[] writerTasks = writerCandidates
                .Select(candidate => InspectContainerWriterAsync(
                    candidate.Name,
                    candidate.IsConfigured,
                    candidate.Mounts,
                    affectedPaths,
                    hostPaths,
                    cancellationToken))
                .ToArray();
            (Exception? Failure, string? IdentityTimeout, List<(string Path, NginxWriterIdentity? MatchedWriter, string? TimeoutError, List<string> DiscoveryErrors)> PathResults)[] writerResults =
                await Task.WhenAll(writerTasks);

            for (int index = 0; index < writerCandidates.Count; index++)
            {
                List<string> coveredPaths = writerCandidates[index].CoveredPaths;
                (Exception? failure, string? identityTimeout, List<(string Path, NginxWriterIdentity? MatchedWriter, string? TimeoutError, List<string> DiscoveryErrors)> pathResults) = writerResults[index];
                if (failure is not null)
                {
                    ExceptionDispatchInfo.Throw(failure);
                }

                if (identityTimeout is not null)
                {
                    foreach (string path in coveredPaths)
                    {
                        unanswered[path].Add(identityTimeout);
                    }
                    continue;
                }

                foreach ((string path, NginxWriterIdentity? matchedWriter, string? timeoutError, List<string> pathErrors) in pathResults)
                {
                    discoveryErrors[path].AddRange(pathErrors);
                    if (timeoutError is not null)
                    {
                        unanswered[path].Add(timeoutError);
                    }
                    else if (matchedWriter is not null)
                    {
                        writers[path].Add(matchedWriter);
                    }
                }
            }
        }

        if (CanProbeHostWriters)
        {
            foreach (var path in affectedPaths)
            {
                var hosts = await ReadHostWritersAsync(new[] { path }, cancellationToken);
                writers[path].AddRange(hosts);
            }
        }

        foreach (var path in affectedPaths)
        {
            if (unanswered[path].Count > 0)
            {
                throw new TimeoutException(unanswered[path][0]);
            }

            var distinct = writers[path]
                .DistinctBy(writer => (writer.Kind, writer.Name, writer.ProcessId, writer.StartIdentity))
                .ToList();
            writers[path].Clear();
            writers[path].AddRange(distinct);
            if (writers[path].Count == 0 && discoveryErrors[path].Count > 0)
            {
                throw new InvalidOperationException(discoveryErrors[path][0]);
            }
        }

        return writers.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<NginxWriterIdentity>)pair.Value,
            pathComparer);
    }

    private static ProcessStartInfo CreateMountInspectionProcess(IReadOnlyList<string> containerNames)
    {
        ProcessStartInfo inspectStart = CreateDockerStartInfo(string.Empty);
        inspectStart.ArgumentList.Add("inspect");
        inspectStart.ArgumentList.Add("--format");
        inspectStart.ArgumentList.Add(InspectFormatTemplate);
        foreach (string name in containerNames)
        {
            inspectStart.ArgumentList.Add(name);
        }

        return inspectStart;
    }

    private static bool MatchesInspectedContainer(
        string requestedContainer,
        string inspectedContainer,
        string? inspectedId)
    {
        string normalizedRequested = requestedContainer.TrimStart('/');
        if (string.Equals(normalizedRequested, inspectedContainer, StringComparison.Ordinal))
        {
            return true;
        }

        return !string.IsNullOrEmpty(inspectedId) &&
            !string.IsNullOrEmpty(requestedContainer) &&
            inspectedId.StartsWith(requestedContainer, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReadMountInspection(
        ProcessCommandResult inspect,
        IReadOnlyList<string> requestedNames,
        IReadOnlyList<string> affectedPaths,
        Dictionary<string, IReadOnlyList<(string Source, string Destination)>> mounts,
        Dictionary<string, string> inspectedIds,
        Dictionary<string, List<string>> discoveryErrors)
    {
        // docker inspect exits non-zero when one requested container stopped between ps and
        // inspect, while still printing the formatted JSON lines for the remaining containers.
        bool headerSeen = false;
        bool outputMalformed = false;
        var seenContainers = new List<(string Name, string Id)>();
        var parsedMounts = new Dictionary<string, IReadOnlyList<(string Source, string Destination)>>(StringComparer.Ordinal);
        var parsedIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformedContainers = new List<string>();

        foreach (string rawLine in inspect.Output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            InspectedContainer? inspected;
            try
            {
                inspected = JsonSerializer.Deserialize<InspectedContainer>(line, _inspectJsonOptions);
            }
            catch (JsonException)
            {
                outputMalformed = true;
                break;
            }

            if (inspected is null || string.IsNullOrWhiteSpace(inspected.Name))
            {
                outputMalformed = true;
                break;
            }

            // Docker prints .Name with a leading slash; strip it so keys match names from docker ps.
            string containerKey = inspected.Name.Trim().TrimStart('/');
            if (string.IsNullOrEmpty(containerKey))
            {
                outputMalformed = true;
                break;
            }

            headerSeen = true;
            string containerId = inspected.Id?.Trim() ?? string.Empty;
            seenContainers.Add((containerKey, containerId));

            var containerMounts = new List<(string Source, string Destination)>();
            bool containerMalformed = false;
            if (inspected.Mounts is not null)
            {
                foreach (InspectedMount mount in inspected.Mounts)
                {
                    // Skip tmpfs and other mounts without a host or volume source.
                    if (string.IsNullOrEmpty(mount.Source))
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(mount.Destination))
                    {
                        containerMalformed = true;
                        break;
                    }

                    containerMounts.Add((mount.Source, mount.Destination));
                }
            }

            if (containerMalformed)
            {
                malformedContainers.Add(containerKey);
            }
            else
            {
                parsedMounts[containerKey] = containerMounts;
                parsedIds[containerKey] = containerId;
            }
        }

        if (outputMalformed || (!headerSeen && inspect.ExitCode == 0))
        {
            if (inspect.ExitCode == 0)
            {
                foreach (string name in requestedNames)
                {
                    foreach (string path in affectedPaths)
                    {
                        discoveryErrors[path].Add(
                            $"docker nginx mount inspection for '{name}' returned invalid output with exit code {inspect.ExitCode}");
                    }
                }
            }

            seenContainers.Clear();
        }
        else
        {
            foreach (KeyValuePair<string, IReadOnlyList<(string Source, string Destination)>> entry in parsedMounts)
            {
                mounts[entry.Key] = entry.Value;
            }

            foreach (KeyValuePair<string, string> entry in parsedIds)
            {
                inspectedIds[entry.Key] = entry.Value;
            }

            foreach (string malformed in malformedContainers)
            {
                foreach (string path in affectedPaths)
                {
                    discoveryErrors[path].Add(
                        $"docker nginx mount inspection for '{malformed}' returned invalid output with exit code {inspect.ExitCode}");
                }
            }
        }

        if (inspect.ExitCode != 0)
        {
            foreach (string name in requestedNames)
            {
                if (seenContainers.Any(seen => MatchesInspectedContainer(name, seen.Name, seen.Id)))
                {
                    continue;
                }

                string failure = BuildDockerCommandFailure($"docker nginx mount inspection for '{name}'", inspect);
                foreach (string path in affectedPaths)
                {
                    discoveryErrors[path].Add(failure);
                }
            }
        }
    }

    private async Task<(
        Exception? Failure,
        string? IdentityTimeout,
        List<(string Path, NginxWriterIdentity? MatchedWriter, string? TimeoutError, List<string> DiscoveryErrors)> PathResults)>
        InspectContainerWriterAsync(
            string name,
            bool isConfigured,
            IReadOnlyList<(string Source, string Destination)> containerMounts,
            IReadOnlyList<string> affectedPaths,
            Dictionary<string, string?> hostPaths,
            CancellationToken cancellationToken)
    {
        var pathResults = new List<(string Path, NginxWriterIdentity? MatchedWriter, string? TimeoutError, List<string> DiscoveryErrors)>();
        NginxWriterIdentity? writer;
        try
        {
            writer = await ReadDockerWriterIdentityAsync(name, cancellationToken);
        }
        catch (TimeoutException timeout)
        {
            return isConfigured
                ? (timeout, null, pathResults)
                : (null, timeout.Message, pathResults);
        }
        catch (InvalidOperationException failure)
        {
            return isConfigured
                ? (failure, null, pathResults)
                : (null, failure.Message, pathResults);
        }

        if (writer is null)
        {
            return isConfigured
                ? (new InvalidOperationException($"Configured nginx writer '{name}' could not be verified for the selected logs"), null, pathResults)
                : (null, null, pathResults);
        }

        foreach (string path in affectedPaths)
        {
            var pathErrors = new List<string>();
            NginxWriterMatch match;
            try
            {
                match = await ReadDockerWriterAsync(
                    name,
                    path,
                    hostPaths[path],
                    containerMounts,
                    writer,
                    pathErrors,
                    cancellationToken);
            }
            catch (TimeoutException timeout)
            {
                pathResults.Add((path, null, timeout.Message, pathErrors));
                continue;
            }

            pathResults.Add((path, match.Matches ? match.Writer : null, null, pathErrors));
        }

        return (null, null, pathResults);
    }

    private async Task<NginxWriterMatch> ReadDockerWriterAsync(
        string containerName,
        string affectedPaths,
        string? hostPath,
        IReadOnlyList<(string Source, string Destination)> mounts,
        NginxWriterIdentity writer,
        List<string> discoveryErrors,
        CancellationToken cancellationToken)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!CanProbeHostWriters)
        {
            var mapped = mounts.Any(mount =>
                IsWithinMount(affectedPaths, mount.Source, comparer) ||
                IsWithinMount(affectedPaths, mount.Destination, comparer));
            return new NginxWriterMatch(writer, mapped);
        }

        var candidates = new List<string>();
        if (hostPath is not null)
        {
            var sourceMount = mounts
                .Where(mount => IsWithinMount(hostPath, mount.Source, comparer))
                .OrderByDescending(mount => mount.Source.Replace('\\', '/').TrimEnd('/').Length)
                .FirstOrDefault();
            var candidate = MapPath(hostPath, sourceMount.Source, sourceMount.Destination);
            if (candidate is not null)
            {
                candidates.Add(candidate);
            }
        }

        var directMount = mounts
            .Where(mount => IsWithinMount(affectedPaths, mount.Destination, comparer))
            .OrderByDescending(mount => mount.Destination.Replace('\\', '/').TrimEnd('/').Length)
            .FirstOrDefault();
        if (MapPath(affectedPaths, directMount.Destination, directMount.Destination) is { } direct)
        {
            candidates.Add(direct);
        }

        var expected = await LogMount.AskAsync(
            () => NginxWriterProbe.ReadIdentity(affectedPaths),
            Path.GetDirectoryName(affectedPaths)!,
            cancellationToken);
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            var process = CreateDockerStartInfo(string.Empty);
            process.ArgumentList.Add("exec");
            process.ArgumentList.Add(containerName);
            process.ArgumentList.Add("sh");
            process.ArgumentList.Add("-c");
            process.ArgumentList.Add("stat -Lc '%d|%i' -- \"$1\"");
            process.ArgumentList.Add("nginx-file-identity");
            process.ArgumentList.Add(candidate);
            var result = await RunLimitedAsync(process, "docker nginx file identity", cancellationToken);
            if (result.TimedOut)
            {
                throw new TimeoutException($"Container '{containerName}' and '{affectedPaths}': {result.Error}");
            }
            if (result.ExitCode != 0)
            {
                discoveryErrors.Add(
                    BuildDockerCommandFailure($"docker nginx file identity for '{containerName}' and '{affectedPaths}'", result));
                continue;
            }

            var parts = result.Output.Trim().Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !ulong.TryParse(parts[0], out var first) ||
                !ulong.TryParse(parts[1], out var second))
            {
                discoveryErrors.Add(
                    $"docker nginx file identity for '{containerName}' and '{affectedPaths}' returned invalid output with exit code {result.ExitCode}");
                continue;
            }
            if (new NginxFileIdentity(first, second) == expected)
            {
                return new NginxWriterMatch(writer, Matches: true);
            }
        }

        return new NginxWriterMatch(writer, Matches: false);
    }

    private async Task<NginxWriterIdentity?> ReadDockerWriterIdentityAsync(
        string containerName,
        CancellationToken cancellationToken)
    {
        ProcessCommandResult identities = await RunLimitedAsync(
            CreateDockerStartInfo(
                $"exec {containerName} sh -c \"pids=\\\"$(cat /run/nginx.pid 2>/dev/null; cat /var/run/nginx.pid 2>/dev/null; pgrep -f 'nginx[:] master' 2>/dev/null)\\\"; for pid in $pids; do case \\\"$pid\\\" in ''|*[!0-9]*) continue;; esac; tr '\\0' ' ' </proc/$pid/cmdline 2>/dev/null | grep -q 'nginx: master' || continue; start=$(awk '{{print $22}}' /proc/$pid/stat 2>/dev/null) || continue; test -n \\\"$start\\\" || continue; printf '%s|%s\\n' \\\"$pid\\\" \\\"$start\\\"; done; printf '{WriterIdentityCheckedMarker}\\n'\""),
            "docker nginx writer identity",
            cancellationToken);
        if (identities.TimedOut)
        {
            // A container that does not answer may still be the writer, so it is never read as "no nginx".
            throw new TimeoutException($"Container '{containerName}': {identities.Error}");
        }
        if (identities.ExitCode is 126 or 127)
        {
            // Docker exits 126/127 when the container cannot invoke or does not have sh.
            return null;
        }
        if (identities.ExitCode != 0)
        {
            throw new InvalidOperationException(
                BuildDockerCommandFailure($"docker nginx writer identity for '{containerName}'", identities));
        }
        if (!HasOutputLine(identities.Output, WriterIdentityCheckedMarker))
        {
            throw new InvalidOperationException(
                $"docker nginx writer identity for '{containerName}' returned unexpected output");
        }

        IEnumerable<NginxWriterIdentity> candidates = identities.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.Equals(line, WriterIdentityCheckedMarker, StringComparison.Ordinal))
            .Select(line => ParseWriterIdentity(NginxWriterKind.Docker, containerName, line))
            .Where(writer => writer is not null)
            .Select(writer => writer!)
            .DistinctBy(writer => (writer.ProcessId, writer.StartIdentity));
        foreach (NginxWriterIdentity candidate in candidates)
        {
            ProcessCommandResult ownership = await RunLimitedAsync(
                CreateDockerStartInfo(
                    $"exec {containerName} sh -c \"owner=$(readlink /proc/self/ns/mnt 2>/dev/null) || exit 5; test -n \\\"$owner\\\" || exit 5; candidate=$(readlink /proc/{candidate.ProcessId}/ns/mnt 2>/dev/null) || exit 6; test \\\"$candidate\\\" = \\\"$owner\\\" || exit 7; start=$(awk '{{print $22}}' /proc/{candidate.ProcessId}/stat 2>/dev/null) || exit 8; test \\\"$start\\\" = '{candidate.StartIdentity}' || exit 8; printf '{WriterOwnershipMatchedMarker}\\n'\""),
                "docker nginx writer ownership",
                cancellationToken);
            if (ownership.TimedOut)
            {
                throw new TimeoutException($"Container '{containerName}': {ownership.Error}");
            }
            if (ownership.ExitCode != 0)
            {
                if (ownership.ExitCode is (>= 5 and <= 8) or 126 or 127)
                {
                    continue;
                }

                throw new InvalidOperationException(
                    BuildDockerCommandFailure($"docker nginx writer ownership for '{containerName}'", ownership));
            }
            if (!HasOutputLine(ownership.Output, WriterOwnershipMatchedMarker))
            {
                throw new InvalidOperationException(
                    $"docker nginx writer ownership for '{containerName}' returned unexpected output");
            }

            return candidate;
        }

        return null;
    }

    private static bool IsWithinMount(
        string path,
        string root,
        StringComparison comparison)
    {
        var normalizedPath = path.Replace('\\', '/').TrimEnd('/');
        var normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
        return string.Equals(normalizedPath, normalizedRoot, comparison) ||
            normalizedPath.StartsWith(normalizedRoot + "/", comparison);
    }

    private static string? MapPath(string path, string fromRoot, string toRoot)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.IsNullOrEmpty(fromRoot) || string.IsNullOrEmpty(toRoot) ||
            !IsWithinMount(path, fromRoot, comparison))
        {
            return null;
        }

        var normalizedPath = path.Replace('\\', '/').TrimEnd('/');
        var normalizedFrom = fromRoot.Replace('\\', '/').TrimEnd('/');
        var normalizedTo = toRoot.Replace('\\', '/').TrimEnd('/');
        var suffix = normalizedPath.Length == normalizedFrom.Length
            ? string.Empty
            : normalizedPath[normalizedFrom.Length..].TrimStart('/');
        return string.IsNullOrEmpty(suffix) ? normalizedTo : $"{normalizedTo}/{suffix}";
    }

    private async Task<IReadOnlyList<NginxWriterIdentity>> ReadHostWritersAsync(
        IReadOnlyList<string>? affectedPaths,
        CancellationToken cancellationToken)
    {
        var process = new ProcessStartInfo
        {
            FileName = "sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.ArgumentList.Add("-c");
        process.ArgumentList.Add(
            "found=; for pid in $(pgrep -f 'nginx[:] master'); do matched=; " +
            "if [ \"$#\" -eq 0 ]; then matched=1; else " +
            "for descriptor in /proc/$pid/fd/*; do resolved=$(readlink \"$descriptor\" 2>/dev/null) || continue; " +
            "case \"$resolved\" in /*) ;; *) continue;; esac; " +
            "case \"$resolved\" in *\" (deleted)\") resolved=${resolved%\" (deleted)\"};; esac; " +
            "current=$(stat -Lc '%d|%i' -- \"/proc/$pid/root$resolved\" 2>/dev/null) || continue; " +
            "matches() { while [ \"$#\" -ge 3 ]; do target=$1; first=$2; second=$3; shift 3; " +
            "if [ \"$current\" = \"$first|$second\" ]; then return 0; fi; done; return 1; }; " +
            "if matches \"$@\"; then matched=1; break; fi; done; fi; " +
            "if [ -n \"$matched\" ]; then start=$(awk '{print $22}' /proc/$pid/stat 2>/dev/null) || continue; " +
            "printf '%s|%s\\n' \"$pid\" \"$start\"; found=1; fi; done; test -n \"$found\"");
        process.ArgumentList.Add("nginx-writer-check");
        if (affectedPaths is not null)
        {
            foreach (var path in affectedPaths)
            {
                process.ArgumentList.Add(path);
                var identity = await LogMount.AskAsync(
                    () => NginxWriterProbe.ReadIdentity(path),
                    Path.GetDirectoryName(path)!,
                    cancellationToken);
                process.ArgumentList.Add(identity.First.ToString());
                process.ArgumentList.Add(identity.Second.ToString());
            }
        }
        ProcessCommandResult result;
        using (var limit = Limit(cancellationToken))
        {
            try
            {
                result = await RunProcessAsync(process, "host nginx writer identity", limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A timeout cannot read as "no host writer": a log rewritten under a writer nobody signals loses lines.
                throw new TimeoutException(
                    $"host nginx writer identity did not finish within {_writerSignalTimeout.TotalSeconds:0} seconds");
            }
        }
        if (result.ExitCode != 0)
        {
            return Array.Empty<NginxWriterIdentity>();
        }

        return result.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => ParseWriterIdentity(NginxWriterKind.Host, "host", line))
            .Where(writer => writer is not null)
            .Select(writer => writer!)
            .ToList();
    }

    private static NginxWriterIdentity? ParseWriterIdentity(
        NginxWriterKind kind,
        string name,
        string output)
    {
        var parts = output.Trim().Split('|', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out var processId) &&
            !string.IsNullOrEmpty(parts[1])
            ? new NginxWriterIdentity(kind, name, processId, parts[1])
            : null;
    }

    private async Task<ProcessCommandResult> SignalWriterAsync(
        NginxWriterIdentity writer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (writer.Kind == NginxWriterKind.Docker)
        {
            return await RunProcessAsync(
                CreateDockerStartInfo(
                    $"exec {writer.Name} sh -c \"start=$(awk '{{print $22}}' /proc/{writer.ProcessId}/stat 2>/dev/null); test \\\"$start\\\" = '{writer.StartIdentity}' && kill -USR1 {writer.ProcessId}\""),
                "docker nginx verified reopen",
                cancellationToken);
        }

        var process = new ProcessStartInfo
        {
            FileName = "sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.ArgumentList.Add("-c");
        process.ArgumentList.Add(
            $"start=$(awk '{{print $22}}' /proc/{writer.ProcessId}/stat 2>/dev/null); " +
            $"test \"$start\" = '{writer.StartIdentity}' && kill -USR1 {writer.ProcessId}");
        return await RunProcessAsync(process, "host nginx verified reopen", cancellationToken);
    }

    private async Task<List<string>> SignalWritersAsync(
        IReadOnlyList<NginxWriterIdentity> writers,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (NginxWriterIdentity writer in writers)
        {
            ProcessCommandResult signal;
            try
            {
                using CancellationTokenSource limit = Limit(cancellationToken);
                signal = await SignalWriterAsync(writer, limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The writers after it are still signaled; the failure list names this one.
                failures.Add($"Failed to reopen nginx writer '{writer.Name}' within {_writerSignalTimeout.TotalSeconds:0} seconds");
                continue;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // A process start failure on one writer must not leave the remaining writers unsignaled.
                failures.Add($"Failed to reopen nginx writer '{writer.Name}': {error.Message}");
                continue;
            }
            if (signal.ExitCode != 0)
            {
                failures.Add(GetSignalError(writer, signal));
            }
        }

        return failures;
    }

    private static string GetSignalError(
        NginxWriterIdentity writer,
        ProcessCommandResult result)
    {
        var message = $"Failed to reopen nginx writer '{writer.Name}' with exit code {result.ExitCode}";
        var error = result.Error.Trim();
        return string.IsNullOrEmpty(error) ? message : $"{message}: {error}";
    }

    // Each command stops after the writer-signal limit, so a hung Docker daemon cannot hold the log lock;
    // the run's token (X on its card) stops it at once.
    private static CancellationTokenSource Limit(CancellationToken cancellationToken)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_writerSignalTimeout);
        return limit;
    }

    // One command of a writer lookup, a container search or a reopen, stopped after 30 seconds. A timeout is marked
    // (TimedOut) and each caller decides what silence means: a writer read throws so the step names the container,
    // the nginx check answers "unknown", and a search moves on to the next container. A hung Docker daemon cannot hold
    // the log lock. The caller's own cancel throws.
    private async Task<ProcessCommandResult> RunLimitedAsync(
        ProcessStartInfo start,
        string label,
        CancellationToken cancellationToken)
    {
        using var limit = Limit(cancellationToken);
        try
        {
            return await RunProcessAsync(start, label, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProcessCommandResult
            {
                // No exit code: the command was stopped.
                ExitCode = -1,
                TimedOut = true,
                Error = $"{label} did not finish within {_writerSignalTimeout.TotalSeconds:0} seconds"
            };
        }
    }

    /// <summary>
    /// Signals nginx to reopen log files. A configured or auto-detected LANCache container is
    /// preferred; when none is found, the host nginx master is signaled locally. Each command stops
    /// after 30 seconds: a container that does not answer the nginx check is skipped, except a sole LANCache-named
    /// container, which stays the target so its writer read names the timeout; a writer that does not answer is
    /// named as not reopened, and a host writer read that does not answer fails the reopen. A cancel of
    /// <paramref name="cancellationToken"/> stops it.
    /// </summary>
    public async Task<LogRotationResult> ReopenNginxLogsAsync(CancellationToken cancellationToken)
    {
        void LogBareMetalFailure(string failureReason, Exception? exception = null)
        {
            var shouldLog = false;
            lock (_bareMetalWarningLock)
            {
                var now = _timeProvider.GetUtcNow();
                if (!_lastBareMetalWarning.HasValue ||
                    now - _lastBareMetalWarning.Value >= _bareMetalWarningThrottle)
                {
                    _lastBareMetalWarning = now;
                    shouldLog = true;
                }
            }

            if (!shouldLog)
            {
                return;
            }

            const string message =
                "Bare-metal nginx log reopen failed: {FailureReason}. Run the manager with " +
                "pid: host; CAP_KILL is granted by default, so root is not required. If signaling " +
                "is denied, ensure CAP_KILL was not removed (for example, via cap_drop), or " +
                "configure the host's logrotate to run 'nginx -s reopen' after rotation.";

            if (exception is null)
            {
                _logger.LogWarning(message, failureReason);
            }
            else
            {
                _logger.LogWarning(exception, message, failureReason);
            }
        }

        try
        {
            var enabled = _configuration.GetValue<bool>("NginxLogRotation:Enabled", false);

            if (!enabled)
            {
                _logger.LogDebug("Nginx log rotation is disabled in configuration");
                return LogRotationResult.Failed("Log rotation is disabled in configuration");
            }

            List<string> configuredNames = ReadConfiguredContainerNames();
            var writers = new List<NginxWriterIdentity>();
            string? detectionError = null;
            if (configuredNames.Count > 0)
            {
                foreach (var containerName in configuredNames)
                {
                    var writer = await ReadDockerWriterIdentityAsync(containerName, cancellationToken);
                    if (writer is null)
                    {
                        return LogRotationResult.Failed(
                            $"Configured nginx writer '{containerName}' could not be verified");
                    }
                    writers.Add(writer);
                }
            }
            else
            {
                var (containerName, error) = await FindMonolithicContainerAsync(cancellationToken);
                detectionError = error;
                if (!string.IsNullOrEmpty(containerName))
                {
                    var writer = await ReadDockerWriterIdentityAsync(containerName, cancellationToken);
                    if (writer is null)
                    {
                        return LogRotationResult.Failed(
                            $"Detected nginx writer '{containerName}' could not be verified");
                    }
                    writers.Add(writer);
                }
            }

            if (writers.Count == 0)
            {
                var hosts = CanProbeHostWriters
                    ? await ReadHostWritersAsync(null, cancellationToken)
                    : Array.Empty<NginxWriterIdentity>();
                if (hosts.Count == 0)
                {
                    // Docker failed or did not answer: that is the cause to name, not a missing pid: host.
                    if (detectionError is { } dockerFailure &&
                        dockerFailure != NoNginxContainerFoundError &&
                        !dockerFailure.Contains("Docker socket", StringComparison.OrdinalIgnoreCase))
                    {
                        return LogRotationResult.Failed(dockerFailure);
                    }

                    const string failureReason =
                        "Host nginx is not visible to the manager; enable pid: host and preserve CAP_KILL";
                    LogBareMetalFailure(failureReason);
                    return LogRotationResult.Failed(
                        failureReason,
                        detectionError?.Contains("Docker socket", StringComparison.OrdinalIgnoreCase) == true);
                }
                writers.AddRange(hosts);
            }

            List<string> failures = await SignalWritersAsync(writers, cancellationToken);

            if (failures.Count == writers.Count)
            {
                return LogRotationResult.Failed(
                    string.Join("; ", failures),
                    detectionError?.Contains("Docker socket", StringComparison.OrdinalIgnoreCase) == true);
            }

            lock (_bareMetalWarningLock)
            {
                _lastBareMetalWarning = null;
            }

            if (failures.Count > 0)
            {
                // Writers that reopened keep their new file; the card names the ones that could not be signaled.
                return new LogRotationResult
                {
                    Success = true,
                    ErrorMessage = string.Join("; ", failures),
                    Requirement = NginxReopenRequirement.Required,
                    Status = NginxReopenStatus.Succeeded
                };
            }

            return LogRotationResult.Succeeded();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed while attempting best-effort nginx log reopen");
            return LogRotationResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Auto-detect the monolithic container by matching name/image hints,
    /// with nginx checks as a fallback when there are multiple candidates.
    /// </summary>
    /// <returns>A tuple of (container name, error message). If container is found, error is null.</returns>
    protected virtual async Task<(string? ContainerName, string? Error)> FindMonolithicContainerAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogDebug("Attempting to auto-detect monolithic container...");

            // Check if docker socket is accessible
            if (!_pathResolver.IsDockerSocketAvailable())
            {
                var error = "Docker socket not mounted. Add /var/run/docker.sock:/var/run/docker.sock to your volumes.";
                _logger.LogDebug("Docker socket not found at /var/run/docker.sock; trying host nginx signaling");
                return (null, error);
            }

            // Get all running containers with names and images
            var processStartInfo = CreateDockerStartInfo(
                "ps --filter status=running --format \"{{.Names}}|{{.Image}}\"");

            var result = await RunLimitedAsync(processStartInfo, "docker ps", cancellationToken);

            if (result.ExitCode != 0)
            {
                var errorMsg = string.IsNullOrWhiteSpace(result.Error) ? "Unknown error" : result.Error.Trim();
                _logger.LogDebug(
                    "docker ps failed with exit code {ExitCode}: {Error}; trying host nginx signaling",
                    result.ExitCode,
                    errorMsg);
                return (null, $"Docker command failed: {errorMsg}");
            }

            var stdout = result.Output;

            static bool LooksLikeLancache(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return false;
                var lower = value.ToLowerInvariant();
                return lower.Contains("lancache") || lower.Contains("monolithic");
            }

            static bool LooksLikeMonolithic(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return false;
                return value.Contains("monolithic", StringComparison.OrdinalIgnoreCase);
            }

            static bool LooksLikeNonCache(string value)
            {
                if (string.IsNullOrWhiteSpace(value)) return false;
                var lower = value.ToLowerInvariant();
                // Sidecars that share the "lancache" name prefix but never run nginx: the
                // manager UI, the DNS resolver, and the database backend (e.g. lancache-db
                // on a postgres image). Excluding them keeps them out of the nginx search.
                return lower.Contains("dns")
                    || lower.Contains("manager")
                    || lower.Contains("postgres")
                    || lower.Contains("redis")
                    || lower.Contains("mariadb")
                    || lower.Contains("mysql");
            }

            var containers = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => !string.IsNullOrEmpty(line))
                .Select(line =>
                {
                    var parts = line.Split('|', 2);
                    var name = parts[0].Trim();
                    var image = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                    return (Name: name, Image: image);
                })
                .Where(container => !string.IsNullOrEmpty(container.Name))
                .ToList();

            var candidates = containers
                .Where(container => LooksLikeLancache(container.Name) || LooksLikeLancache(container.Image))
                .Where(container => !LooksLikeNonCache(container.Name) && !LooksLikeNonCache(container.Image))
                .ToList();

            var monolithicCandidates = candidates
                .Where(container => LooksLikeMonolithic(container.Name) || LooksLikeMonolithic(container.Image))
                .ToList();

            if (monolithicCandidates.Count == 1)
            {
                var match = monolithicCandidates[0];
                _logger.LogInformation("Auto-detected monolithic container: {ContainerName}", match.Name);
                return (match.Name, null);
            }

            if (monolithicCandidates.Count > 1)
            {
                foreach (var candidate in monolithicCandidates)
                {
                    (bool? hasNginx, _) = await ContainerHasNginxAsync(candidate.Name, cancellationToken);
                    if (hasNginx == true)
                    {
                        _logger.LogInformation("Auto-detected monolithic container: {ContainerName}", candidate.Name);
                        return (candidate.Name, null);
                    }
                }

                var fallbackName = monolithicCandidates[0].Name;
                _logger.LogWarning("Multiple monolithic containers matched; using {ContainerName} without nginx validation.", fallbackName);
                return (fallbackName, null);
            }

            if (candidates.Count == 1)
            {
                var match = candidates[0];
                // A single "lancache"-named match is ambiguous: a database or other sidecar
                // can share the prefix, so confirm nginx is actually present before claiming
                // it as the reopen target. If it is not, keep searching for a real nginx host.
                // A LANCache-named container that did not answer stays the target: its writer read then names the
                // timeout, and another container that runs nginx is never signaled in its place.
                (bool? hasNginx, _) = await ContainerHasNginxAsync(match.Name, cancellationToken);
                if (hasNginx != false)
                {
                    _logger.LogInformation("Auto-detected monolithic container: {ContainerName}", match.Name);
                    return (match.Name, null);
                }

                _logger.LogDebug(
                    "Sole lancache-named container {ContainerName} has no nginx; continuing search.",
                    match.Name);
            }

            if (candidates.Count > 1)
            {
                foreach (var candidate in candidates)
                {
                    (bool? hasNginx, _) = await ContainerHasNginxAsync(candidate.Name, cancellationToken);
                    if (hasNginx == true)
                    {
                        _logger.LogInformation("Auto-detected monolithic container: {ContainerName}", candidate.Name);
                        return (candidate.Name, null);
                    }
                }

                var fallbackName = candidates[0].Name;
                _logger.LogWarning("Multiple containers matched lancache; using {ContainerName} without nginx validation.", fallbackName);
                return (fallbackName, null);
            }

            // Fall back to any container with nginx installed, but still skip the known
            // sidecars so a manager/dns/database container is never picked as the target.
            string? lastCheckError = null;
            foreach (var container in containers)
            {
                if (LooksLikeNonCache(container.Name) || LooksLikeNonCache(container.Image)) continue;

                (bool? hasNginx, string? checkError) = await ContainerHasNginxAsync(container.Name, cancellationToken);
                if (hasNginx is null)
                {
                    lastCheckError ??= checkError;
                    continue;
                }

                if (hasNginx != true) continue;

                // Found a container with nginx
                _logger.LogInformation("Found container with nginx: {ContainerName}", container.Name);
                return (container.Name, null);
            }

            if (lastCheckError is not null)
            {
                _logger.LogDebug(
                    "Nginx container check did not finish: {Error}; trying host nginx signaling",
                    lastCheckError);
                return (null, lastCheckError);
            }

            // No suitable container found

            _logger.LogDebug("No suitable nginx container found; trying host nginx signaling");
            return (null, NoNginxContainerFoundError);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Container detection failed; trying host nginx signaling");
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// Whether a container runs nginx; null when it did not answer within the limit or could not be checked, which is not "no nginx".
    /// </summary>
    private async Task<(bool? HasNginx, string? Error)> ContainerHasNginxAsync(string containerName, CancellationToken cancellationToken)
    {
        try
        {
            ProcessStartInfo processStartInfo = CreateDockerStartInfo(
                $"exec {containerName} sh -c \"if which nginx >/dev/null 2>&1 || command -v nginx >/dev/null 2>&1; then printf '{NginxCheckFoundMarker}\\n'; else printf '{NginxCheckMissingMarker}\\n'; fi\"");

            ProcessCommandResult result = await RunLimitedAsync(processStartInfo, "docker exec nginx-check", cancellationToken);
            if (result.TimedOut)
            {
                return (null, result.Error);
            }

            if (result.ExitCode is 126 or 127)
            {
                // Docker exits 126/127 when the container cannot invoke or does not have sh.
                return (false, null);
            }

            if (result.ExitCode != 0)
            {
                return (null, BuildDockerCommandFailure($"nginx-check for '{containerName}'", result));
            }

            if (HasOutputLine(result.Output, NginxCheckFoundMarker))
            {
                return (true, null);
            }

            if (HasOutputLine(result.Output, NginxCheckMissingMarker))
            {
                return (false, null);
            }

            return (null, $"nginx-check for '{containerName}' returned unexpected output");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "docker exec nginx-check");
        }
    }

    private static bool HasOutputLine(string output, string marker)
    {
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(line, marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildDockerCommandFailure(string commandDescription, ProcessCommandResult result)
    {
        string message = $"{commandDescription} failed with exit code {result.ExitCode}";
        string error = result.Error.Trim();
        return string.IsNullOrEmpty(error) ? message : $"{message}: {error}";
    }

    private static ProcessStartInfo CreateDockerStartInfo(string arguments) => new()
    {
        FileName = "docker",
        Arguments = arguments,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    /// <summary>
    /// Shell prefix shared by the host probe and signal scripts: resolves the host nginx pid and
    /// exits with <see cref="HostPidNotVisibleExitCode"/> before either script acts on it, so both
    /// stay in lockstep instead of drifting the way the probe-only guard once did.
    /// </summary>
    private static string BuildHostPidResolutionScript() =>
        $"pid={HostNginxPidExpression}; " +
        $"if [ -z \"$pid\" ]; then exit {HostPidNotVisibleExitCode}; fi; ";

    private static ProcessStartInfo CreateHostProbeStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            BuildHostPidResolutionScript() +
            $"printf '{HostPidVisibleMarker}\\n'; kill -0 \"$pid\"");
        return startInfo;
    }

    /// <summary>
    /// Test seam for commands that production runs through the shared process manager.
    /// </summary>
    protected virtual Task<ProcessCommandResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        string label,
        CancellationToken cancellationToken = default) =>
        _processManager.RunAsync(startInfo, label: label, cancellationToken: cancellationToken);

}
