using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.Logging.Abstractions;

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

    /// <summary>
    /// The code is approved while a refresh still reads the games. The sign-in is saved beside it, and the refresh goes
    /// on only for the account that signed in; the login saved here names no account when <paramref name="refreshedXuid"/> is null.
    /// </summary>
    [Theory]
    [InlineData("xuid", OperationStatus.Completed)]
    [InlineData(null, OperationStatus.Canceled)]
    [InlineData("other-xuid", OperationStatus.Canceled)]
    public async Task AnXboxSignInApprovedDuringARefreshIsSavedWhileTheRefreshStillRunsAsync(string? refreshedXuid, OperationStatus refreshEnd)
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var answers = new SignInPollHandler(auth) { PollBody = SignedInTokenBody };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, answers);
        Task<XboxCatalogRefreshResult> held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth, RunTrigger.Scheduled, refreshedXuid);
        Guid refreshId = harness.Notifications.XboxLifecycleEvents()[0].OperationId;
        try
        {
            await harness.Service.StartLoginAsync();
            await WaitForAsync(() => SignInStates(harness.Notifications).Contains(OperationStatus.Completed));

            Assert.False(held.IsCompleted, "the refresh ended before the sign-in was saved");
            Assert.True(harness.Service.IsAuthenticated);
            Assert.Equal("signed-in", harness.AuthStorage.GetAuthData().RefreshToken);
            Assert.Equal("xuid", harness.AuthStorage.GetAuthData().Xuid);
            await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
            Assert.Equal(0, RefreshGate(harness).CurrentCount);
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        Exception? ended = await Record.ExceptionAsync(() => held.WaitAsync(TimeSpan.FromSeconds(30)));
        if (refreshEnd == OperationStatus.Completed) Assert.Null(ended);
        else Assert.IsAssignableFrom<OperationCanceledException>(ended);
        Assert.Equal(refreshEnd,
            Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal && e.OperationId == refreshId).Status);
        Assert.True(harness.Service.IsAuthenticated);
        Assert.Equal("signed-in", harness.AuthStorage.GetAuthData().RefreshToken);
        Assert.Equal("xuid", harness.AuthStorage.GetAuthData().Xuid);
        await AssertOneMoreRefreshRunsAsync(harness);
    }

    [Theory]
    [InlineData("logout", OperationStatus.Canceled, OperationStatus.Canceled)]
    [InlineData("cancel", OperationStatus.Canceled, OperationStatus.Completed)]
    [InlineData("expiry", OperationStatus.Failed, OperationStatus.Completed)]
    public async Task AnXboxSignInBesideARefreshShowsInProgressAndItsEndLeavesTheGateToTheRefreshAsync(
        string ending, OperationStatus signInEnd, OperationStatus refreshEnd)
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            HoldFirstHarvest = true,
            DeviceCodeExpiresIn = ending == "expiry" ? 3 : 900
        };
        using var answers = new SignInPollHandler(auth);
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, answers);
        Task<XboxCatalogRefreshResult> held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth, RunTrigger.Scheduled);
        try
        {
            await harness.Service.StartLoginAsync();
            await WaitForAsync(() => SignInStates(harness.Notifications).Contains(OperationStatus.Queued));
            Assert.True(harness.Service.GetAuthStatus().LoginInProgress, "a sign-in beside a refresh is not reported as in progress");

            if (ending == "logout") await harness.Service.LogoutAsync();
            if (ending == "cancel") harness.Service.CancelLogin();
            // The ending is the last thing the sign-in sends, so nothing of it is left to save the login after this.
            await WaitForAsync(() => SignInStates(harness.Notifications).Contains(signInEnd));
            Assert.False(harness.Service.GetAuthStatus().LoginInProgress);
            Assert.False(held.IsCompleted);
            Assert.Equal(0, RefreshGate(harness).CurrentCount);
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        // A refresh whose login Logout removed ends as canceled; the other two endings leave its login in place.
        Exception? ended = await Record.ExceptionAsync(() => held.WaitAsync(TimeSpan.FromSeconds(30)));
        if (refreshEnd == OperationStatus.Completed) Assert.Null(ended);
        else Assert.IsAssignableFrom<OperationCanceledException>(ended);
        Assert.Equal(refreshEnd, Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal).Status);
        Assert.Equal(ending == "logout" ? null : "replacement", harness.AuthStorage.GetAuthData().RefreshToken);
        Assert.DoesNotContain(OperationStatus.Completed, SignInStates(harness.Notifications));
        await AssertOneMoreRefreshRunsAsync(harness);
    }

    [Theory]
    [InlineData(true, "signed-in")]
    [InlineData(false, "replacement")]
    public async Task ARefreshAskedForDuringAnXboxSignInThatBeganBesideAnotherRefreshWaitsForItsEndAsync(bool approved, string tokenRead)
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var answers = new SignInPollHandler(auth);
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, answers);
        Task<XboxCatalogRefreshResult> held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth);
        Task<XboxCatalogRefreshResult> asked;
        try
        {
            await harness.Service.StartLoginAsync();
            await WaitForAsync(() => SignInStates(harness.Notifications).Contains(OperationStatus.Queued));
            asked = harness.Service.RefreshNowAsync();
        }
        finally
        {
            auth.ReleaseFirstHarvest();
        }

        // The sign-in is still open when the first refresh has read its games.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(TimeSpan.FromSeconds(30)));
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(asked.IsCompleted, "the second refresh ran beside the open sign-in");
        Assert.Single(harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted));
        Assert.Equal(["original"], answers.RenewedTokens);

        if (approved) answers.PollBody = SignedInTokenBody;
        else harness.Service.CancelLogin();
        await asked.WaitAsync(TimeSpan.FromSeconds(30));

        // It renewed the login the sign-in left, so it ran after the sign-in had ended.
        Assert.Equal(["original", tokenRead], answers.RenewedTokens);
        await WaitForAsync(() => SignInStates(harness.Notifications).Contains(approved ? OperationStatus.Completed : OperationStatus.Canceled));
        await AssertOneMoreRefreshRunsAsync(harness);
    }

    /// <summary>The refresh waited for the sign-in, and the sign-in stores its game count right after the refresh read the login.</summary>
    [Fact]
    public async Task ARefreshReadsTheGamesWhenTheSignInStoresItsCountBesideItsFirstReadOfTheLoginAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true };
        using var answers = new SignInPollHandler(auth);
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        CountBesideTheReadStorage? storage = null;
        using var harness = new Harness(catalog, answers,
            createStorage: (paths, encryption) => storage = new CountBesideTheReadStorage(paths, encryption));
        await harness.Service.StartLoginAsync();
        await WaitForAsync(() => SignInStates(harness.Notifications).Contains(OperationStatus.Queued));
        Task<XboxCatalogRefreshResult> asked = harness.Service.RefreshNowAsync();
        answers.TitlesWaitFor = storage!.HoldTheCountUntilTheNextRead();

        answers.PollBody = SignedInTokenBody;
        await asked.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["signed-in"], answers.RenewedTokens);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
    }

    /// <summary>The sign-in was saved beside the running refresh, and stores its game count while the refresh looks who is signed in.</summary>
    [Fact]
    public async Task ARunningRefreshGoesOnWhenTheSignInStoresItsCountBesideItsCheckOfTheLoginAsync()
    {
        using var auth = new StubDeviceCodeHandler { TokenBody = ApprovedTokenBody, CompleteHarvest = true, HoldFirstHarvest = true };
        using var answers = new SignInPollHandler(auth) { PollBody = SignedInTokenBody };
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        CountBesideTheReadStorage? storage = null;
        using var harness = new Harness(catalog, answers,
            createStorage: (paths, encryption) => storage = new CountBesideTheReadStorage(paths, encryption));
        Task<XboxCatalogRefreshResult> held = await HoldRefreshGateOnAStalledTitleReadAsync(harness, auth, xuid: "xuid");
        answers.TitlesWaitFor = storage!.HoldTheCountUntilTheNextRead();
        await harness.Service.StartLoginAsync();
        await WaitForAsync(() => SignInStates(harness.Notifications).Contains(OperationStatus.Completed));

        auth.ReleaseFirstHarvest();
        await held.WaitAsync(TimeSpan.FromSeconds(30));

        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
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

    /// <summary>Starts a signed-in refresh and returns it once its read of the owned titles is stalled, holding the gate.
    /// The saved login names the account <paramref name="xuid"/>, or none.</summary>
    private static async Task<Task<XboxCatalogRefreshResult>> HoldRefreshGateOnAStalledTitleReadAsync(
        Harness harness,
        StubDeviceCodeHandler auth,
        RunTrigger trigger = RunTrigger.Manual,
        string? xuid = null)
    {
        SaveXboxLogin(harness);
        harness.AuthStorage.UpdateAuthData(stored => stored.Xuid = xuid);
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

    private static SemaphoreSlim RefreshGate(Harness harness) =>
        DepotImportTests.Get<SemaphoreSlim>(harness.Service, "_refreshGate");

    internal static List<OperationStatus> SignInStates(RecordingNotifications notifications) => notifications
        .EventsFor(SignalREvents.XboxMappingAuthStateChanged)
        .OfType<SignalRNotifications.XboxMappingAuthStateChanged>()
        .Select(state => state.Status)
        .ToList();

    /// <summary>Whoever held the gate gave it back exactly once: one more refresh runs, and the gate is free after it.</summary>
    private static async Task AssertOneMoreRefreshRunsAsync(Harness harness)
    {
        await harness.Service.RefreshNowAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, RefreshGate(harness).CurrentCount);
    }

    private const string SignedInTokenBody = """{"access_token":"access","refresh_token":"signed-in"}""";

    /// <summary>Answers a sign-in's poll with <see cref="PollBody"/> and leaves every other request, a token renewal
    /// included, to <paramref name="inner"/>.</summary>
    private sealed class SignInPollHandler(StubDeviceCodeHandler inner) : DelegatingHandler(inner)
    {
        /// <summary>Not approved yet unless a test sets it.</summary>
        public string PollBody { get; set; } = """{"error":"authorization_pending"}""";

        /// <summary>A read of the owned titles that starts from now on waits for this.</summary>
        public Task TitlesWaitFor { get; set; } = Task.CompletedTask;

        public List<string> RenewedTokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            // TaskCompletionSource.Task takes no token
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal)) await TitlesWaitFor.WaitAsync(cancellationToken);
            if (url == XboxAuthConstants.TokenUrl)
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (!body.Contains("grant_type=refresh_token", StringComparison.Ordinal)) return StubHttpMessageHandler.JsonResponse(PollBody);
                RenewedTokens.Add(StubHttpMessageHandler.SentRefreshToken(body));
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Lets a sign-in go on to store its game count once a refresh has read the login.</summary>
    private sealed class CountBesideTheReadStorage(IPathResolver paths, SecureStateEncryptionService encryption)
        : XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption)
    {
        private readonly SaveBesideRead _besideRead = new();

        public Task HoldTheCountUntilTheNextRead()
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _besideRead.OnNextRead(() =>
            {
                read.SetResult();
                return Task.CompletedTask;
            });
            return read.Task;
        }

        public override (long Version, XboxAuthData Auth) GetIntegrationSnapshot()
        {
            (long Version, XboxAuthData Auth) snapshot = base.GetIntegrationSnapshot();
            _besideRead.AfterRead(SyncRoot, snapshot.Version, () => IntegrationVersion);
            return snapshot;
        }
    }
}
