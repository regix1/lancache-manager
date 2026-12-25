using System.Reflection;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;

namespace LancacheManager.Tests;

public partial class XboxScheduledRefreshProgressTests
{
    [Fact]
    public async Task AScheduledXboxRefreshBehindAStalledTitleReadFailsOnTheConflictKeyAndIsRetriedAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SetRefreshGateWaitLimit(harness, TimeSpan.FromMilliseconds(500));
        var held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth);
        var ended = new TaskCompletionSource<(string? Error, RunWarning? Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Service.RunCompleted = (_, _, error, reason, _, _) => ended.TrySetResult((error, reason));
        // One scheduled tick the way the schedule loop runs it: ExecuteWorkAsync under RunScheduledWorkAsync. The
        // process-wide schedule gate a registry in another test may have set is lifted for the tick, as
        // CacheSizeScanNotificationFlagTests does.
        var work = typeof(XboxCatalogMappingService)
            .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<CancellationToken, Task>>(harness.Service);
        var runScheduledWork = typeof(ScheduledServiceBase).GetMethod("RunScheduledWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var scheduleGate = ScheduledServiceBase.ScheduleRunGate;
        ScheduledServiceBase.ScheduleRunGate = null;
        using var stopping = new CancellationTokenSource();
        Task tick;
        try
        {
            var startedUtc = DateTime.UtcNow;
            tick = (Task)runScheduledWork.Invoke(harness.Service,
                [harness.Service.ScheduleServiceKey, RunTrigger.Scheduled, work, "{ServiceName} run failed", (Action)(() => { }), null, true, stopping.Token])!;
            Assert.True(await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10))) == ended.Task,
                "the scheduled Xbox refresh still waits for the gate a stalled title read holds, long past its limit");

            var (error, reason) = await ended.Task;
            Assert.NotNull(error);
            Assert.Equal("errors.conflict.overlappingEntity", reason?.StageKey);
            // The failed tick backs off for the 1-minute error delay and runs again then, not at the next 12-hour tick.
            Assert.InRange(harness.Service.NextRunUtc!.Value, startedUtc.AddSeconds(50), DateTime.UtcNow.AddSeconds(70));
            Assert.False(tick.IsCompleted, "the failed tick returned without waiting out its retry back-off");
            Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete));
        }
        finally
        {
            ScheduledServiceBase.ScheduleRunGate = scheduleGate;
            auth.ReleaseFirstHarvest();
        }

        await held.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        await Record.ExceptionAsync(() => tick.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AnXboxSignInNudgeThatMeetsAHeldGateRunsItsRefreshOnceTheGateFreesAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        SetRefreshGateWaitLimit(harness, TimeSpan.FromMilliseconds(200));
        var held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth);
        Task<XboxCatalogRefreshResult> nudge;
        try
        {
            // The daemon sign-in nudge refreshes with the manual trigger and no limit (XboxCatalogMappingService.HandleDaemonAuthenticated).
            nudge = harness.Service.RefreshNowAsync(RunTrigger.Manual);
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.False(nudge.IsCompleted,
                "the sign-in nudge's refresh ended while the gate was still held, so its catalog refresh was dropped");
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        await held.WaitAsync(TimeSpan.FromSeconds(30));
        await nudge.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete).Count);
    }

    [Fact]
    public async Task AnXboxSignInsStalledTitleReadLeavesTheRefreshGateFreeAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);

        await harness.Service.StartLoginAsync(null, caller: new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true));
        // The sign-in is saved and its read of the owned titles is held here.
        await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
        try
        {
            var refresh = harness.Service.RefreshNowAsync();
            Assert.True(await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(10))) == refresh,
                "a catalog refresh still waits for the refresh gate behind the sign-in's stalled title read");
            await refresh;
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete).Count == 2);
    }

    [Fact]
    public async Task AnXboxSignInWaitingForTheRefreshGateShowsInProgressAndLogoutEndsItUnsavedAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        var held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth, RunTrigger.Scheduled);
        try
        {
            await harness.Service.StartLoginAsync();
            await Task.Delay(TimeSpan.FromSeconds(1));
            // Parked at the gate: Microsoft was never asked whether the code is approved.
            Assert.DoesNotContain(harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged)
                    .OfType<SignalRNotifications.XboxMappingAuthStateChanged>(),
                state => state.Status == OperationStatus.Queued);
            Assert.True(harness.Service.GetAuthStatus().LoginInProgress,
                "a sign-in waiting for the refresh gate is not reported as in progress");

            await harness.Service.LogoutAsync();
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        // The refresh read the games of the login that Logout removed, so it ends as canceled.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(TimeSpan.FromSeconds(30)));
        // The gate is free and the token endpoint answers approved: a sign-in still alive would save now.
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(harness.Service.IsAuthenticated, "the sign-in that Logout ended was saved after the gate freed");
        Assert.DoesNotContain(harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged)
                .OfType<SignalRNotifications.XboxMappingAuthStateChanged>(),
            state => state.Status == OperationStatus.Completed);
    }

    /// <summary>The card ends as canceled, so the schedule must not count a failure and try again after a minute.</summary>
    [Fact]
    public async Task AScheduledXboxRefreshWhoseAccountIsDeletedIsNoFailureOfTheScheduleAsync()
    {
        using var rig = new RenewalRig();
        rig.Handler.OnTitles = () =>
            rig.Storage.ClearAccountLoginsAsync(new HashSet<Guid> { rig.Owner.AccountId!.Value }, CancellationToken.None);
        string? recorded = null;
        rig.Service.RunCompleted = (_, _, error, _, _, _) => recorded = error;
        Func<CancellationToken, Task> work = typeof(XboxCatalogMappingService)
            .GetMethod("ExecuteWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<CancellationToken, Task>>(rig.Service);
        MethodInfo runScheduledWork = typeof(ScheduledServiceBase).GetMethod("RunScheduledWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Func<string, RunTrigger, Task<string?>>? scheduleGate = ScheduledServiceBase.ScheduleRunGate;
        ScheduledServiceBase.ScheduleRunGate = null;
        try
        {
            (bool shuttingDown, bool runFailed) = await ((Task<(bool, bool)>)runScheduledWork.Invoke(rig.Service,
                [rig.Service.ScheduleServiceKey, RunTrigger.Scheduled, work, "{ServiceName} run failed", (Action)(() => { }), null, true, CancellationToken.None])!)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(shuttingDown);
            Assert.False(runFailed);
        }
        finally
        {
            ScheduledServiceBase.ScheduleRunGate = scheduleGate;
        }
        Assert.Null(recorded);
        Assert.Equal("canceled", rig.LastRunStatus());
    }

    /// <summary>Starts a signed-in refresh and returns it once its read of the owned titles is stalled, holding the gate.</summary>
    private static async Task<Task<XboxCatalogRefreshResult>> HoldRefreshGateOnAStalledTitleReadAsync(
        Harness harness,
        StubDeviceCodeHandler auth,
        RunTrigger trigger = RunTrigger.Manual)
    {
        SaveXboxLogin(harness);
        StateTestMethods.SignIn(harness.Service);

        Task<XboxCatalogRefreshResult> refresh = harness.Service.RefreshNowAsync(trigger);
        await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
        return refresh;
    }

    private static void SetRefreshGateWaitLimit(Harness harness, TimeSpan limit)
    {
        var field = typeof(XboxCatalogMappingService).GetField("_refreshGateWaitLimit", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(field is not null, "the scheduled Xbox refresh has no limit on its wait for the refresh gate");
        field.SetValue(harness.Service, limit);
    }
}
