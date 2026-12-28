// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Core.Services.Xbox;

/// <summary>
/// The Xbox catalog-mapping run itself. Each mapping service keeps its own pipeline because the work
/// genuinely differs - Xbox collects from two catalog sources and then resolves and backfills, Epic
/// resolves only, Steam crawls PICS - so only the reporting contract is shared
/// (<see cref="MappingOperationReporter"/>). Everything else about the service, including the DI
/// dependencies and the daemon subscriptions this file reads, lives in XboxCatalogMappingService.cs.
/// </summary>
public partial class XboxCatalogMappingService
{
    /// <summary>Terminal stage key for a run that collected nothing because Xbox is signed out.</summary>
    private const string XboxSignInSkipStageKey = "signalr.xboxMapping.skippedNotSignedIn";

    // How long the scheduled tick waits for the refresh gate. Worst case it must clear: a sign-in holds the gate
    // through its approval wait, which ends at the device code's expiry (Microsoft issues 900 s), and its account
    // checks after it (four requests, each under HttpClient's 100 s default timeout). 30 minutes clears both with
    // room for a refresh pass ahead of it; a tick still blocked after that fails and is retried after the back-off.
    private readonly TimeSpan _refreshGateWaitLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Scheduled tick: collect the catalog from authenticated daemon sessions and resolve downloads.
    /// Only the tick waits for the gate with a limit: its failure is recorded on the schedule and retried,
    /// while the sign-in nudge runs detached, so a limit there would drop its refresh with no message.
    /// </summary>
    protected override async Task ExecuteWorkAsync(CancellationToken cancellationToken)
    {
        // _startupReconnect is an already-running Task that takes no cancellation token.
        await _startupReconnect.WaitAsync(cancellationToken);
        if (!await _refreshGate.WaitAsync(_refreshGateWaitLimit, cancellationToken))
        {
            throw new ConflictException("Another Xbox catalog refresh or sign-in is still running.")
            {
                StageKey = "errors.conflict.overlappingEntity"
            };
        }
        try
        {
            await RunCatalogPassAsync(CurrentRunTrigger, CurrentRunNotice, cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Runs one catalog collection + download-resolution pass. Shared by the scheduled tick and the
    /// on-authentication nudge. Serialized via <c>_refreshGate</c>. When neither the manager-side MSA
    /// session nor any prefill daemon session is signed in there is no catalog to read, so the run
    /// reports itself skipped instead of walking the pipeline and claiming a completed refresh.
    /// </summary>
    /// <param name="trigger">Why this pass is running. The caller supplies it because a nudge from a
    /// fresh daemon login is a user action, while the loop's own tick is not, and the notification
    /// mode the user set gates the two differently.</param>
    public async Task<XboxCatalogRefreshResult> RefreshNowAsync(
        RunTrigger trigger = RunTrigger.Manual,
        RunNotice? notice = null,
        CancellationToken cancellationToken = default)
    {
        // _startupReconnect is an already-running Task that takes no cancellation token.
        await _startupReconnect.WaitAsync(cancellationToken);
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            return await RunCatalogPassAsync(trigger, notice, cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>One catalog collection + download-resolution pass, run by a caller that holds <c>_refreshGate</c>.</summary>
    private async Task<XboxCatalogRefreshResult> RunCatalogPassAsync(
        RunTrigger trigger,
        RunNotice? notice,
        CancellationToken cancellationToken)
    {
        await using var reporter = new MappingOperationReporter(
            _notifications,
            _operationTracker,
            MappingOperations.Xbox,
            notice ?? new RunNotice(EffectiveNotificationMode, trigger),
            _logger,
            cancellationToken: cancellationToken);

        try
        {
            await reporter.StartAsync(CreateXboxMappingContext());

            var daemon = ResolveDaemonService();
            if (daemon == null)
            {
                _logger.LogDebug("XboxPrefillDaemonService unavailable - skipping the daemon catalog source");
            }

            // Being signed in decides only whether there is a NEW catalog to collect. The two
            // collection steps below are already gated individually; the two after them need no
            // account at all - resolving downloads matches against patterns already in the
            // database, and banner backfill reads the public DisplayCatalog with no token.
            // Returning here would leave every download logged since the last signed-in pass
            // sitting as an unnamed row, which for a daemon-only setup is nearly always.
            //
            // A saved login that cannot be read ends the run as failed with that reason, after the steps that need no
            // account.
            RunWarning? libraryFailure = null;
            long releaseVersion = _authStorage.IntegrationReleaseVersion;
            bool hasSavedLogin = false;
            try
            {
                hasSavedLogin = _authStorage.ReadHasSavedCredentials();
            }
            catch (Exception ex)
            {
                libraryFailure = new RunWarning("errors.integration.loginFileUnreadable", new Dictionary<string, object?>());
                _logger.LogWarning(ex, "Xbox catalog refresh could not read the saved login");
            }

            bool usesManagerLogin = IsAuthenticated || hasSavedLogin;
            bool signedIn = usesManagerLogin || daemon?.IsAnyDaemonAuthenticated() == true;
            if (!signedIn)
            {
                _logger.LogInformation(
                    "Xbox catalog refresh: no Microsoft account is signed in, so no new catalog is collected - resolving downloads against the stored patterns instead");

                // No catalog collection to show, and this pass may well change nothing, so it goes
                // quiet rather than claiming 20/45/70/90 and then reporting it did nothing.
                reporter.SuppressProgress();
            }

            var newPatterns = 0;
            // A step that fails is counted and the pass goes on: the steps after it read what is already
            // stored, so one bad source still leaves the rest worth doing. A shutdown cancel still ends the
            // run; an HttpClient timeout (a cancel whose inner exception is a TimeoutException) is counted.
            var failedSteps = 0;
            await reporter.ReportAsync(
                20,
                "signalr.xboxMapping.collecting",
                CreateXboxMappingContext());
            if (libraryFailure is null && usesManagerLogin)
            {
                try
                {
                    WorkCount library = await HarvestManagerCatalogAsync(
                        reporter.ProgressReport("signalr.xboxMapping.readingLibrary", 20, 45, () => CreateXboxMappingContext()),
                        waits => reporter.ReportAsync(
                            20,
                            waits ? "common.notifications.operationWaiting" : "signalr.xboxMapping.collecting",
                            CreateXboxMappingContext()),
                        reporter.Token);
                    newPatterns += library.Done;
                    if (library.Failed > 0) failedSteps++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
                {
                    libraryFailure = RefusalReason(ex);
                    if (libraryFailure is null)
                    {
                        failedSteps++;
                    }
                    _logger.LogWarning(ex, "Xbox manager-side catalog harvest failed during catalog refresh");
                }
            }

            await reporter.ReportAsync(
                45,
                "signalr.xboxMapping.collecting",
                CreateXboxMappingContext(newPatterns: newPatterns));
            if (daemon != null)
            {
                var sessions = await daemon.RefreshCatalogFromActiveSessionsAsync(reporter.Token);
                newPatterns += sessions.Done;
                failedSteps += sessions.Failed;
            }

            await reporter.ReportAsync(
                70,
                "signalr.xboxMapping.resolving",
                CreateXboxMappingContext(newPatterns: newPatterns));
            var resolved = 0;
            try
            {
                resolved = await _mappingService.ResolveDownloadsAsync(reporter.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
            {
                failedSteps++;
                _logger.LogWarning(ex, "Xbox download naming failed during catalog refresh");
            }

            await reporter.ReportAsync(
                90,
                "signalr.xboxMapping.backfilling",
                CreateXboxMappingContext(newPatterns, resolved));
            var bannersStored = 0;
            try
            {
                var banners = await _mappingService.BackfillMissingBannerArtAsync(reporter.Token);
                bannersStored = banners.Done;
                failedSteps += banners.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
            {
                failedSteps++;
                _logger.LogWarning(ex, "Xbox banner-art backfill failed during catalog refresh");
            }

            // The re-tag count stays out of this line: the naming pass logs its own count once its renames are
            // done, and when it throws after some renames have committed, the count here is still 0.
            _logger.LogInformation(
                "Xbox catalog refresh: {NewPatterns} new CDN pattern(s), {Banners} banner(s) stored",
                newPatterns, bannersStored);

            if (failedSteps > 0)
            {
                reporter.SetWarning(new RunWarning(
                    "common.notifications.warnings.xboxStepsFailed",
                    new Dictionary<string, object?> { ["count"] = failedSteps }));
            }

            // Report skipped only when nobody was signed in AND the pass changed nothing AND nothing
            // failed, so a signed-out run that still did work reads as the work it was, and one whose
            // banner save failed reads as unfinished rather than as having nothing to do. Banner backfill
            // counts here because it writes to the database - it needs no account, so a signed-out pass
            // can store art, and calling that run "skipped" would claim it did nothing.
            if (libraryFailure is not null)
            {
                await reporter.CompleteFailedAsync(libraryFailure, CreateXboxMappingContext(newPatterns, resolved));
            }
            else if (usesManagerLogin && _authStorage.IntegrationReleaseVersion != releaseVersion)
            {
                // The login was signed out or its account deleted during the run, so there are no games to count.
                throw new OperationCanceledException();
            }
            else
            {
                // Re-read the session after the library read so a login that succeeded with nothing new
                // completes. A login Microsoft refused is a libraryFailure and ended above.
                bool signedInAfterRead = IsAuthenticated || daemon?.IsAnyDaemonAuthenticated() == true;
                bool changedNothing = !signedInAfterRead && newPatterns == 0 && resolved == 0 && bannersStored == 0;
                if (changedNothing && failedSteps == 0)
                {
                    await reporter.CompleteSkippedAsync(
                        XboxSignInSkipStageKey,
                        CreateXboxMappingContext(newPatterns, resolved));
                }
                else
                {
                    await reporter.CompleteAsync(
                        success: true,
                        context: CreateXboxMappingContext(newPatterns, resolved));
                }
            }

            return new XboxCatalogRefreshResult { NewPatterns = newPatterns, Resolved = resolved };
        }
        catch (OperationCanceledException ex)
        {
            // A login that was removed ends the run without a cancel of it, and the schedule would record that as a
            // failure. A request that timed out stays one, so the schedule tries again.
            if (ex.InnerException is not TimeoutException) reporter.RequestCancellation();
            await reporter.CompleteAsync(
                success: false,
                canceled: true,
                context: CreateXboxMappingContext());
            throw;
        }
        catch (Exception ex)
        {
            RunWarning? refusal = RefusalReason(ex);
            if (refusal is not null)
            {
                await reporter.CompleteFailedAsync(refusal, CreateXboxMappingContext());
            }
            else
            {
                await reporter.CompleteAsync(
                    success: false,
                    error: ex.Message,
                    context: CreateXboxMappingContext(errorDetail: ex.Message));
            }
            throw;
        }
    }

    private Dictionary<string, object?> CreateXboxMappingContext(
        int newPatterns = 0,
        int resolved = 0,
        string? errorDetail = null) =>
        new()
        {
            ["gamesDiscovered"] = _gamesDiscovered,
            ["newPatterns"] = newPatterns,
            ["resolved"] = resolved,
            ["errorDetail"] = errorDetail,
        };
}
