// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Services.BattleNet;
using LancacheManager.Models;

namespace LancacheManager.Infrastructure.Services;

/// <summary>
/// One-shot startup pass of <see cref="BattleNetMappingService.ResolveDownloadsAsync"/>.
/// The Blizzard TACT catalog is compiled into the binary, so its contents only ever change
/// when a new build ships; without this pass, downloads left unnamed by an older catalog
/// stay unnamed until the next log-processing batch happens to run (indefinitely on a quiet
/// cache). Running the resolve once after boot makes a catalog update take effect
/// immediately. The post-ingest resolve in RustLogProcessorService remains the steady-state
/// path; this covers only the catalog-changed-between-runs window.
/// </summary>
public class BattleNetMappingStartupResolveService : BackgroundService
{
    /// <summary>Lets migrations and DB warmup settle before the first query.</summary>
    private static readonly TimeSpan _startupDelay = TimeSpan.FromSeconds(30);

    private readonly BattleNetMappingService _mappingService;
    private readonly ILogger<BattleNetMappingStartupResolveService> _logger;
    private readonly TaskCompletionSource<bool> _firstPassComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _passStarted;

    public BattleNetMappingStartupResolveService(
        BattleNetMappingService mappingService,
        ILogger<BattleNetMappingStartupResolveService> logger)
    {
        _mappingService = mappingService;
        _logger = logger;
    }

    /// <summary>
    /// Marks the pass as started before the host moves on. Set here rather than in ExecuteAsync because
    /// StartAsync returns before ExecuteAsync runs, and a scan asked in that window must still wait. The
    /// host calls this only when the pass is registered as a hosted service.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _passStarted = true;
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Waits for the first pass, so a detection scan asked at boot reads the Blizzard downloads the pass
    /// names. Returns at once when the pass never started (no database, or background services disabled).
    /// Waits at most 60 s, the bound the start-up detection run uses for the reconciliation scan; past it
    /// the scan runs and rows the pass has not named yet appear at the next scan. Never throws, so a scan
    /// canceled while waiting ends through its own canceled token.
    /// </summary>
    public async Task WaitForFirstPassAsync(CancellationToken cancellationToken)
    {
        if (!_passStarted)
        {
            return;
        }

        Task timeoutTask = Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
        // A canceled token also ends the delay, and that is the scan stopping, not a timeout.
        if (await Task.WhenAny(_firstPassComplete.Task, timeoutTask) == timeoutTask && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Timed out waiting for the startup Blizzard mapping pass; detecting anyway");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken);
            var resolved = await _mappingService.ResolveDownloadsAsync(
                new RunNotice(NotificationMode.Hidden, RunTrigger.Startup), stoppingToken);
            if (resolved > 0)
            {
                _logger.LogInformation(
                    "Startup Blizzard mapping pass resolved {Count} downloads left unnamed by an older catalog",
                    resolved);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Startup Blizzard mapping pass canceled by shutdown");
        }
        catch (Exception ex)
        {
            // Best-effort backfill: the post-ingest resolve covers the same rows on the next
            // processed batch, so a startup failure must never take the app down.
            _logger.LogWarning(ex, "Startup Blizzard mapping pass failed (non-fatal)");
        }
        finally
        {
            // A failed or canceled pass still releases the detection scans waiting on it.
            _firstPassComplete.TrySetResult(true);
        }
    }
}
