using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Middleware;
using LancacheManager.Security;
using LancacheManager.Core.Services.Xbox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Proves the scheduled Xbox catalog refresh owns a tracked operation and drives the universal bar:
/// <see cref="XboxCatalogMappingService.RefreshNowAsync"/> registers exactly one tracker op, emits
/// operationId-scoped lifecycle events with non-decreasing percent, and finishes with exactly one
/// terminal event. It also proves visibility lives on the operation's notice: a run under Silent still
/// emits every lifecycle event (never transport suppression) and is drawn as a background row.
/// The run executes with no authenticated session, no daemon, and an empty database, so it takes the
/// signed-out branch: started plus a terminal that names the skip rather than a completed refresh.
/// </summary>
[Collection(nameof(DownloadsEndedEventCollection))]
public partial class XboxScheduledRefreshProgressTests
{
    [Fact]
    public async Task ScheduledRefresh_RegistersSingleTrackerOp_EmitsMonotonicProgress_AndOneTerminalAsync()
    {
        using var harness = new Harness();

        var terminalCount = 0;
        // The tracker starts the terminal notification as fire-and-forget and only invokes its
        // OperationTerminal subscribers several statements later, so the recorded notification can
        // land first and leave this counter at zero. Wait on the signal this test actually asserts
        // on as well, or the assert below races the handler.
        var trackerTerminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Tracker.OperationTerminal += info =>
        {
            if (info.Type == OperationType.XboxMapping)
            {
                Interlocked.Increment(ref terminalCount);
                trackerTerminal.TrySetResult();
            }
        };

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await trackerTerminal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var events = harness.Notifications.XboxLifecycleEvents();

        // Exactly one tracker op: every event carries the same non-empty operationId, and the tracker
        // fired its terminal exactly once for this type.
        var operationIds = events.Select(e => e.OperationId).Distinct().ToList();
        Assert.Single(operationIds);
        Assert.NotEqual(Guid.Empty, operationIds[0]);
        Assert.Equal(1, Volatile.Read(ref terminalCount));

        // At least one running progress tick and a single terminal.
        Assert.Contains(events, e => !e.IsTerminal);
        var terminals = events.Where(e => e.IsTerminal).ToList();
        Assert.Single(terminals);

        // Percent is non-decreasing across the emitted sequence.
        var percents = events.Select(e => e.PercentComplete).ToList();
        for (var i = 1; i < percents.Count; i++)
        {
            Assert.True(percents[i] >= percents[i - 1],
                $"percent regressed: {percents[i - 1]} -> {percents[i]}");
        }

        // The harness runs signed out, so this run had nothing to read and terminates as Skipped
        // with no work claimed. Success stays true because nothing went wrong.
        var terminal = terminals[0];
        Assert.True(terminal.Success);
        Assert.Equal(OperationStatus.Skipped, terminal.Status);
        Assert.Equal(0.0, terminal.PercentComplete);

        // A REST refresh passes no notice, so it builds a manual one in the default Manual mode: a card.
        var notice = harness.Tracker.GetOperation(operationIds[0])!.Notice!;
        Assert.Equal(NotificationMode.Manual, notice.Mode);
        Assert.Equal(RunTrigger.Manual, notice.Trigger);
        Assert.Equal(RunVisibility.Card, harness.Tracker.GetRuns().Runs.Single(run => run.OperationId == operationIds[0]).Visibility);

        // The op reached a terminal state (nothing left active for this type).
        Assert.Empty(harness.Tracker.GetActiveOperations(OperationType.XboxMapping));
    }

    [Fact]
    public async Task ScheduledRefresh_Silent_StillEmitsLifecycle_AsABackgroundRowAsync()
    {
        using var harness = new Harness();

        // Under Silent the run must not draw a card, but its events still emit.
        harness.Service.SetNotificationMode(NotificationMode.Silent);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var events = harness.Notifications.XboxLifecycleEvents();

        Assert.True(events.Count >= 2, "lifecycle events must always emit, even when silent");
        Assert.Contains(events, e => e.IsTerminal);
        var terminal = events.Single(e => e.IsTerminal);
        Assert.Equal(RunVisibility.Background,
            harness.Tracker.GetRuns().Runs.Single(run => run.OperationId == terminal.OperationId).Visibility);

        // The terminal still reports success (display gating never changes the outcome).
        Assert.True(terminal.Success);
    }

    [Theory]
    [InlineData(RunTrigger.Scheduled)]
    [InlineData(RunTrigger.Startup)]
    [InlineData(RunTrigger.RunAll)]
    public async Task ScheduledRefresh_RegistersTheNoticeItWasAdmittedWithAsync(RunTrigger trigger)
    {
        using var harness = new Harness();
        var admitted = new RunNotice(NotificationMode.Manual, trigger);

        await harness.Service.RefreshNowAsync(trigger, admitted);
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var terminal = harness.Notifications.XboxLifecycleEvents().Single(e => e.IsTerminal);
        Assert.Same(admitted, harness.Tracker.GetOperation(terminal.OperationId)!.Notice);
    }

    [Theory]
    [InlineData(NotificationMode.All, RunVisibility.Card)]
    [InlineData(NotificationMode.Manual, RunVisibility.Card)]
    [InlineData(NotificationMode.Silent, RunVisibility.Background)]
    [InlineData(NotificationMode.Hidden, RunVisibility.Hidden)]
    public async Task SignInRun_RegistersAFreshManualNoticeInTheScheduleModeAsync(NotificationMode mode, RunVisibility visibility)
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"shared-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = new Harness(authHandler: auth);

        // The last scheduled refresh ran with a different notice; the sign-in must not inherit it.
        var scheduled = new RunNotice(NotificationMode.Hidden, RunTrigger.Scheduled);
        await harness.Service.RefreshNowAsync(RunTrigger.Scheduled, scheduled);
        harness.Service.SetNotificationMode(mode);

        await harness.Service.StartLoginAsync();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var started = Assert.IsType<ScheduledRunStartedEvent>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted).Last());
        var notice = harness.Tracker.GetOperation(started.OperationId)!.Notice!;
        Assert.NotSame(scheduled, notice);
        Assert.Equal(mode, notice.Mode);
        Assert.Equal(RunTrigger.Manual, notice.Trigger);
        Assert.Equal(visibility,
            harness.Tracker.GetRuns().Runs.Single(run => run.OperationId == started.OperationId).Visibility);
    }

    [Fact]
    public async Task ScheduledRefresh_SignedOut_ReportsSkippedStageKeyAsync()
    {
        using var harness = new Harness();

        // No manager MSA session and no daemon: there is no catalog to read, so the run must say so
        // instead of walking the pipeline and finishing on the ordinary "completed" stage key.
        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var events = harness.Notifications.XboxLifecycleEvents();
        var terminal = events.Single(e => e.IsTerminal);

        Assert.Equal("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
        Assert.NotEqual("signalr.xboxMapping.completed", terminal.StageKey);

        // The wire status has to say it too. The stage key alone still left status "completed" on
        // the frame, so a run that read nothing announced itself as a finished one.
        Assert.Equal(OperationStatus.Skipped, terminal.Status);

        // Nothing happened, so nothing is claimed: no fabricated 100%.
        Assert.Equal(0d, terminal.PercentComplete);

        // The collection stages never ran, so started is the only non-terminal event.
        Assert.Single(events, e => !e.IsTerminal);
    }

    [Fact]
    public void PostAuthenticationMapping_UsesTheSharedRefreshGate()
    {
        var source = ReadLoginSource();

        var reporterIndex = source.IndexOf(
            "reporter = new MappingOperationReporter(",
            StringComparison.Ordinal);
        var pollMethodIndex = source.IndexOf(
            "private async Task RunLoginPollAsync",
            StringComparison.Ordinal);
        var waitIndex = source.IndexOf(
            "Task gateRequest = _refreshGate.WaitAsync(gateRequestEnd.Token);",
            StringComparison.Ordinal);
        var pollIndex = source.IndexOf(
            "await _authClient.PollForTokenAsync(deviceCode, login.ExpiresAtUtc, attempt.Token)",
            StringComparison.Ordinal);
        var harvestIndex = source.IndexOf(
            "var account = await _authClient.AuthenticateAccountAsync(",
            StringComparison.Ordinal);
        var startIndex = source.IndexOf(
            "await reporter.StartAsync(CreateXboxMappingContext(), login: login)",
            StringComparison.Ordinal);
        var releaseIndex = source.IndexOf(
            "_refreshGate.Release();",
            StringComparison.Ordinal);
        var logoutIndex = source.IndexOf(
            "public async Task LogoutAsync(IntegrationCaller? caller = null)",
            StringComparison.Ordinal);

        Assert.True(reporterIndex >= 0, "the sign-in must own a mapping reporter");
        Assert.True(pollMethodIndex > reporterIndex,
            "the reporter must be built in StartLoginAsync, so one operation id covers the whole sign-in");
        Assert.True(waitIndex > pollMethodIndex, "the sign-in must ask for the shared refresh gate");
        Assert.True(pollIndex > waitIndex,
            "the sign-in must ask for the shared refresh gate before its wait for approval, so a later refresh waits for it");
        Assert.True(harvestIndex > pollIndex,
            "the Xbox authentication chain must follow device approval");
        Assert.True(startIndex > harvestIndex,
            "mapping must not start until the Xbox authentication chain succeeds");
        Assert.True(releaseIndex > startIndex && releaseIndex < logoutIndex,
            "the sign-in must give the shared refresh gate back after its mapping starts, or an early exit leaks it");
    }

    [Fact]
    public void SignInCardCarriesTheWaitingStageKey()
    {
        // Waiting for device approval is authentication state, not a mapping lifecycle stage.
        var source = ReadLoginSource();

        Assert.DoesNotContain(
            "reporter.StartAsync(CreateXboxMappingContext(), XboxAwaitingSignInStageKey",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "XboxAwaitingSignInStageKey = \"signalr.xbox.mapping.authenticating\"",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AwaitingSignInMatchesTheScheduleRegistryLookup()
    {
        // ServiceScheduleRegistry looks this member up with these exact flags and drops it when the
        // type is not an exact match. A field, a method or a bool? reads back as absent, and the row
        // then says nothing at all rather than failing loudly.
        var property = typeof(XboxCatalogMappingService).GetProperty(
            "AwaitingSignIn",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        Assert.NotNull(property);
        Assert.Equal(typeof(bool), property!.PropertyType);

        using var harness = new Harness();
        Assert.False((bool)property.GetValue(harness.Service)!);

        // The half the reflection check above cannot see: it pins the property against this test's
        // own copy of the name, so editing the registry's literal instead would leave both green and
        // the row silent. Pin the registry's own call site too, so the pair has to move together.
        Assert.Contains(
            "GetPropertyValue(service.GetType(), service, \"AwaitingSignIn\", typeof(bool))",
            ReadScheduleRegistrySource(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoginInProgress_StaysTrue_WhileThePollWaitsForApprovalAsync()
    {
        using var auth = new StubDeviceCodeHandler();
        using var harness = new Harness(authHandler: auth);

        await harness.Service.StartLoginAsync(caller: new IntegrationCaller(null, null, false));
        await WaitForAsync(() => harness.Service.AwaitingSignIn);

        // The device code is on screen and Microsoft has not been told anything yet. Nobody is signed
        // in, so this pair is what a browser that lost its socket would read, and calling it dead would
        // throw away a login the user is still completing.
        var waiting = harness.Service.GetAuthStatus();
        Assert.True(waiting.LoginInProgress);
        Assert.False(waiting.IsAuthenticated);

        harness.Service.CancelLogin();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var ended = harness.Service.GetAuthStatus();
        Assert.False(ended.LoginInProgress);
        Assert.False(ended.IsAuthenticated);
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingProgress));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete));
    }

    [Fact]
    public async Task LoginInProgress_StaysTrue_AfterApproval_WhileAwaitingSignInIsFalseAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"AT","refresh_token":"RT"}"""
        };
        using var harness = new Harness(authHandler: auth);

        await harness.Service.StartLoginAsync();

        // Approved, and now stuck in the catalog harvest. This is the stretch that made AwaitingSignIn
        // useless as a "login alive" signal: it is false here, exactly as it is when no login runs at
        // all, while the attempt is very much still working.
        await auth.ChainReached.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(harness.Service.AwaitingSignIn);

        var harvesting = harness.Service.GetAuthStatus();
        Assert.True(harvesting.LoginInProgress);
        Assert.False(harvesting.IsAuthenticated);

        // Let the chain fail. Both flags now read false together, which is the only pair that means the
        // attempt is over and did not work.
        auth.ReleaseChain();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var failed = harness.Service.GetAuthStatus();
        Assert.False(failed.LoginInProgress);
        Assert.False(failed.IsAuthenticated);
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingProgress));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete));
    }

    [Fact]
    public async Task SupersededLogin_PreservesTheEarlierSavedLoginAndMakesTheReplacementActiveAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true,
            HoldFirstAccountCheck = true
        };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var other = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true, true);
        using var signer = XblRequestSigner.CreateNew();
        var key = signer.ExportPkcs8Base64();
        harness.AuthStorage.SaveSavedLogin(owner.AccountId!.Value, new XboxAuthData { RefreshToken = "refresh-a", DeviceKeyPkcs8 = key });
        harness.AuthStorage.SaveSavedLogin(other.AccountId!.Value, new XboxAuthData { RefreshToken = "refresh-b" });
        var challenge = await harness.Service.StartLoginAsync(caller: owner);
        await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
        var requests = auth.DeviceRequests;
        var savedA = File.ReadAllBytes(Path.Combine(harness.AuthStorage.GetAuthDirectory(), "saved", $"{owner.AccountId:N}.json"));
        await Assert.ThrowsAsync<ConflictException>(() => harness.Service.StartLoginAsync(caller: other));
        Assert.Throws<ForbiddenException>(() => harness.Service.CancelLogin(other, challenge.AttemptId));
        Assert.Equal(requests, auth.DeviceRequests);
        Assert.Equal(savedA, File.ReadAllBytes(Path.Combine(harness.AuthStorage.GetAuthDirectory(), "saved", $"{owner.AccountId:N}.json")));
        auth.ReleaseFirstHarvest();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        Assert.Equal(owner.AccountId, harness.AuthStorage.GetAuthData().OwnerAccountId);
        Assert.Equal("new-refresh", harness.AuthStorage.GetAuthData().RefreshToken);
        Assert.Equal(key, harness.AuthStorage.GetAuthData().DeviceKeyPkcs8);
        Assert.Equal("refresh-b", harness.AuthStorage.GetSavedLogin(other.AccountId.Value).RefreshToken);
    }

    [Fact]
    public async Task NullOwnerLogin_UpdatesOnlyTheSharedActiveLoginAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"shared-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = new Harness(authHandler: auth);
        var account = Guid.NewGuid();

        await harness.Service.StartLoginAsync();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var active = harness.AuthStorage.GetAuthData();
        var saved = harness.AuthStorage.GetSavedLogin(account);

        Assert.Null(active.OwnerAccountId);
        Assert.Equal("shared-refresh", active.RefreshToken);
        Assert.Null(saved.RefreshToken);
        Assert.Null(saved.DeviceKeyPkcs8);
        Assert.Single(harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted));
        Assert.Single(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete));
    }

    [Fact]
    public async Task AccountLevelRefusalSendsTheStageKeyAndNoErrorStringAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"AT","refresh_token":"RT"}""",
            ChainStatus = HttpStatusCode.Unauthorized,
            ChainBody = """{"XErr":2148916238}"""
        };
        using var harness = new Harness(authHandler: auth);

        await harness.Service.StartLoginAsync();
        await auth.ChainReached.WaitAsync(TimeSpan.FromSeconds(20));
        auth.ReleaseChain();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingStarted));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingProgress));
        Assert.Empty(harness.Notifications.EventsFor(SignalREvents.XboxMappingComplete));

        var authState = Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        Assert.Equal(OperationStatus.Failed, authState.Status);
        Assert.Equal("signalr.xbox.mapping.errors.childAccount", authState.StageKey);
        Assert.Null(authState.Error);
        Assert.Null(authState.Message);
    }

    [Fact]
    public async Task AnXboxSignInWhoseDeviceCodeRunsOutSaysItExpiredAsync()
    {
        using var auth = new StubDeviceCodeHandler { DeviceCodeExpiresIn = 2 };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(caller: owner);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        var authState = Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        Assert.Equal(OperationStatus.Failed, authState.Status);
        Assert.Equal("errors.integration.attemptExpired", authState.StageKey);
    }

    [Fact]
    public async Task AnXboxSignInApprovedTooLateForItsCodeSaysItExpiredAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true,
            HoldFirstAccountCheck = true,
            DeviceCodeExpiresIn = 3
        };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        var challenge = await harness.Service.StartLoginAsync(caller: owner);
        await auth.FirstHarvestReached.WaitAsync(TimeSpan.FromSeconds(20));
        // Release only after the code's own limit has passed, so the harvest's next check finds the sign-in over.
        while (DateTime.UtcNow <= challenge.ExpiresAtUtc.AddMilliseconds(200))
        {
            await Task.Delay(25);
        }

        auth.ReleaseFirstHarvest();
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        var authState = Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        Assert.Equal(OperationStatus.Failed, authState.Status);
        Assert.Equal("errors.integration.attemptExpired", authState.StageKey);
    }

    [Fact]
    public async Task AnXboxSignInWhoseCodeRunsOutAfterItsAccountIsSavedStaysSignedInAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true,
            DeviceCodeExpiresIn = 3
        };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var held = false;
        var expiry = DateTime.MaxValue;
        // The first event after the account is saved is held until the code's limit has passed, as a slow client
        // connection holds it in production.
        harness.Notifications.OnNotify = _ =>
        {
            if (!held && harness.Service.IsAuthenticated)
            {
                held = true;
                while (DateTime.UtcNow <= expiry.AddMilliseconds(300))
                {
                    Thread.Sleep(25);
                }
            }
        };

        var challenge = await harness.Service.StartLoginAsync(caller: owner);
        expiry = challenge.ExpiresAtUtc;
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        var authState = Assert.IsType<SignalRNotifications.XboxMappingAuthStateChanged>(
            harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Last());
        Assert.Equal(OperationStatus.Completed, authState.Status);
        Assert.True(harness.Service.IsAuthenticated);
    }

    [Fact]
    public async Task TheEndOfAnXboxSignInIsSentAfterItsStatusEndsAsync()
    {
        using var auth = new StubDeviceCodeHandler { DeviceCodeExpiresIn = 2 };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var seen = new ConcurrentQueue<bool>();
        harness.Notifications.OnNotify = name =>
        {
            if (name == SignalREvents.XboxMappingAuthStateChanged)
            {
                seen.Enqueue(harness.Service.GetAuthStatus().LoginInProgress);
            }
        };

        await harness.Service.StartLoginAsync(caller: owner);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        Assert.False(seen.Last());
    }

    [Fact]
    public async Task AnXboxSignInsEndingIsReadableByItsAttemptIdWhenItsEventIsSentAsync()
    {
        using var auth = new StubDeviceCodeHandler { DeviceCodeExpiresIn = 2 };
        using var harness = new Harness(authHandler: auth);
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var attempt = Guid.NewGuid();
        var endings = new ConcurrentQueue<IntegrationLoginEnding?>();
        harness.Notifications.OnNotify = name =>
        {
            if (name == SignalREvents.XboxMappingAuthStateChanged)
            {
                endings.Enqueue(harness.Service.GetAuthStatus(owner, attempt).LoginEnding);
            }
        };

        await harness.Service.StartLoginAsync(caller: owner, attemptId: attempt);
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        await WaitForAsync(() => harness.Notifications.EventsFor(SignalREvents.XboxMappingAuthStateChanged).Count >= 2);

        Assert.Null(endings.First());
        var ending = Assert.IsType<IntegrationLoginEnding>(endings.Last());
        Assert.Equal(attempt, ending.AttemptId);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("errors.integration.attemptExpired", ending.StageKey);
    }

    [Fact]
    public async Task ASecondXboxSignInPollsWhileTheFirstStillLoadsBannerArtAsync()
    {
        const string catalogJson =
            """
            {"Products":[{"ProductId":"9NBLGGH4R315","LocalizedProperties":[{"ProductTitle":"Test Title",
            "Images":[{"Uri":"//store-images.example/banner.jpg","ImagePurpose":"Poster"}]}]}]}
            """;
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true
        };
        var catalog = new StubCatalogHandler(catalogJson) { HoldFirst = true };
        using var harness = new Harness(catalog, auth);
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping
            {
                ProductId = "9NBLGGH4R315",
                Title = "Test Title",
                ImageUrl = null
            });
            await db.SaveChangesAsync();
        }
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(caller: owner);
        // The first sign-in saved its account and waits on a banner lookup the test holds.
        await catalog.FirstReached.WaitAsync(TimeSpan.FromSeconds(20));
        await harness.Service.StartLoginAsync(caller: owner);
        try
        {
            await WaitForAsync(() => SignInStates(harness.Notifications).Count(authState => authState == OperationStatus.Queued) >= 2);
        }
        finally
        {
            catalog.ReleaseFirst();
        }
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
    }

    [Fact]
    public void SuccessMarksTheSessionBeforeTheAttemptIsCleared()
    {
        // A client reads loginInProgress and isAuthenticated from one snapshot, and treats false/false
        // as a dead login. So the session flag has to be set before the attempt is cleared: swap these
        // and a login that succeeded reports false/false for as long as the finally takes to run, and
        // the modal says it failed.
        var source = ReadLoginSource();

        var pollIndex = source.IndexOf("private async Task RunLoginPollAsync", StringComparison.Ordinal);
        var authenticatedIndex = source.IndexOf("_isAuthenticated = true;", pollIndex, StringComparison.Ordinal);
        var clearedIndex = source.IndexOf("_loginReporter = null;", pollIndex, StringComparison.Ordinal);

        Assert.True(authenticatedIndex > pollIndex);
        Assert.True(clearedIndex > authenticatedIndex,
            "the session must be marked authenticated before the login attempt is cleared");
    }

    /// <summary>Polls until <paramref name="condition"/> holds, so a background poll loop can be waited on.</summary>
    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the login never reached the expected state");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// Stands in for the MSA device-code endpoints so a login can be driven with no Microsoft account.
    /// Hands out a code that polls once a second, answers the token endpoint from <see cref="TokenBody"/>,
    /// and holds every later request - the XBL token chain - until <see cref="ReleaseChain"/>, so a test
    /// can park a login in the stretch after approval.
    /// </summary>
    internal sealed class StubDeviceCodeHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _chainReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _chainReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstHarvestReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstHarvestReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _titleHubCalls;
        private int _xstsCalls;
        public int DeviceRequests { get; private set; }

        /// <summary>What the token endpoint answers. Pending keeps the poll waiting for approval.</summary>
        public string TokenBody { get; init; } = """{"error":"authorization_pending"}""";

        /// <summary>Seconds the device code stays valid, as the device-code endpoint's <c>expires_in</c>.</summary>
        public int DeviceCodeExpiresIn { get; init; } = 900;

        public bool CompleteHarvest { get; init; }

        public bool HoldFirstHarvest { get; init; }

        /// <summary>Holds the first XSTS request, an account check before the sign-in is saved, on the same
        /// <see cref="FirstHarvestReached"/> / <see cref="ReleaseFirstHarvest"/> pair as <see cref="HoldFirstHarvest"/>.</summary>
        public bool HoldFirstAccountCheck { get; init; }

        /// <summary>Store product ids the titlehub lists as owned. Each one resolves through DisplayCatalog and
        /// GetBasePackage to one file, so the harvest yields one fragment per title. Left empty titlehub lists none.</summary>
        public IReadOnlyList<string> OwnedProductIds { get; init; } = [];

        /// <summary>Completes once the login is past approval and into the XBL token chain.</summary>
        public Task ChainReached => _chainReached.Task;

        public Task FirstHarvestReached => _firstHarvestReached.Task;

        /// <summary>What the XBL token chain answers once released. The default is a bodyless failure;
        /// a 401 carrying an XErr is what makes Microsoft's refusal a classified one.</summary>
        public HttpStatusCode ChainStatus { get; init; } = HttpStatusCode.ServiceUnavailable;

        public string? ChainBody { get; init; }

        public void ReleaseChain() => _chainReleased.TrySetResult();

        public void ReleaseFirstHarvest() => _firstHarvestReleased.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url == XboxAuthConstants.DeviceCodeUrl)
            {
                DeviceRequests++;
                return StubHttpMessageHandler.JsonResponse(
                    $$"""
                    {"user_code":"ABCD-EFGH","device_code":"DEV",
                     "verification_uri":"https://microsoft.com/link","interval":1,"expires_in":{{DeviceCodeExpiresIn}}}
                    """);
            }

            if (url == XboxAuthConstants.TokenUrl)
            {
                return StubHttpMessageHandler.JsonResponse(TokenBody);
            }

            if (CompleteHarvest)
            {
                if (url is XboxAuthConstants.UserAuthUrl or XboxAuthConstants.DeviceAuthUrl)
                {
                    return StubHttpMessageHandler.JsonResponse("""{"Token":"xbl-token"}""");
                }

                if (url == XboxAuthConstants.XstsAuthUrl)
                {
                    if (HoldFirstAccountCheck && Interlocked.Increment(ref _xstsCalls) == 1)
                    {
                        _firstHarvestReached.TrySetResult();
                        await _firstHarvestReleased.Task;
                    }

                    return StubHttpMessageHandler.JsonResponse(
                        """{"Token":"xsts-token","DisplayClaims":{"xui":[{"uhs":"uhs","xid":"xuid"}]}}""");
                }

                if (url.StartsWith(XboxAuthConstants.ProfileBaseUrl, StringComparison.Ordinal))
                {
                    return StubHttpMessageHandler.JsonResponse(
                        """{"profileUsers":[{"settings":[{"id":"Gamertag","value":"Test Gamer"}]}]}""");
                }

                if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal))
                {
                    if (HoldFirstHarvest && Interlocked.Increment(ref _titleHubCalls) == 1)
                    {
                        _firstHarvestReached.TrySetResult();
                        await _firstHarvestReleased.Task;
                    }

                    return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new
                    {
                        titles = OwnedProductIds.Select(id => new { titleId = id, pfn = $"pfn.{id}", name = $"Title {id}", productId = id })
                    }));
                }

                if (url.StartsWith(XboxAuthConstants.DisplayCatalogBaseUrl, StringComparison.Ordinal))
                {
                    var productId = OwnedProductIds.Single(id => url.Contains($"bigIds={id}", StringComparison.Ordinal));
                    return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new
                    {
                        Products = new[]
                        {
                            new { ProductId = productId, DisplaySkuAvailabilities = new[] { new { Sku = new { Properties = new { Packages = new[] { new { ContentId = $"content-{productId}" } } } } } } }
                        }
                    }));
                }

                if (url.StartsWith(XboxAuthConstants.PackageServiceBaseUrl, StringComparison.Ordinal))
                {
                    var file = new
                    {
                        FileName = "game.msixvc",
                        FileSize = 1,
                        RelativeUrl = $"/filestreamingservice/files/{Guid.NewGuid()}",
                        CdnRootPaths = new[] { "http://assets1.xboxlive.com" }
                    };
                    return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new { PackageFound = true, PackageFiles = new[] { file } }));
                }
            }

            _chainReached.TrySetResult();
            // TaskCompletionSource.Task takes no token
            await _chainReleased.Task.WaitAsync(cancellationToken);
            var refused = new HttpResponseMessage(ChainStatus);
            if (ChainBody is not null)
            {
                refused.Content = new StringContent(ChainBody, Encoding.UTF8, "application/json");
            }

            return refused;
        }

        protected override void Dispose(bool disposing)
        {
            _chainReleased.TrySetResult();
            _firstHarvestReleased.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private static string ReadLoginSource() => File.ReadAllText(Path.Combine(
        FindRepositoryRoot(),
        "Api",
        "LancacheManager",
        "Core",
        "Services",
        "Xbox",
        "XboxCatalogMappingService.Authentication.cs"));

    private static string ReadScheduleRegistrySource() => File.ReadAllText(Path.Combine(
        FindRepositoryRoot(),
        "Api",
        "LancacheManager",
        "Core",
        "Services",
        "System",
        "ServiceScheduleRegistry.cs"));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Api")) &&
                Directory.Exists(Path.Combine(directory.FullName, "Web")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    // ---- harness (hand-rolled; no mocking framework, matching the suite idiom) ----

    [Fact]
    public async Task SignedOutRefreshThatStoresBannerArtReportsCompletedNotSkippedAsync()
    {
        // Banner backfill needs no Microsoft account - it reads the public DisplayCatalog - and it
        // WRITES to the database when it finds art. So a signed-out pass that stores a banner has done
        // real work, and calling it "skipped" would tell the user nothing happened when a row changed.
        // The skip test used to count only new patterns and re-tagged downloads, which is what let this
        // through.
        const string catalogJson =
            """
            {"Products":[{"ProductId":"9NBLGGH4R315","LocalizedProperties":[{"ProductTitle":"Test Title",
            "Images":[{"Uri":"//store-images.example/banner.jpg","ImagePurpose":"Poster"}]}]}]}
            """;

        using var harness = new Harness(new StubCatalogHandler(catalogJson));

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping
            {
                ProductId = "9NBLGGH4R315",
                Title = "Test Title",
                ImageUrl = null
            });
            await db.SaveChangesAsync();
        }

        // No manager MSA session and no daemon, so this run is signed out exactly like the skip test.
        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var terminal = harness.Notifications.XboxLifecycleEvents().Single(e => e.IsTerminal);

        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);

        // And the art actually landed, so the run really did change something.
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            var stored = Assert.Single(db.XboxGameMappings.ToList());
            Assert.False(string.IsNullOrEmpty(stored.ImageUrl));
        }
    }

    [Fact]
    public async Task ABannerPassThatCannotSaveEndsTheRefreshCompletedWithAStepWarningAsync()
    {
        // Signed out and nothing else to do, so before the banner step was counted this run read as
        // skipped: the failed save looked the same as a pass with nothing to store.
        const string catalogJson =
            """
            {"Products":[{"ProductId":"9NBLGGH4R315","LocalizedProperties":[{"ProductTitle":"Test Title",
            "Images":[{"Uri":"//store-images.example/banner.jpg","ImagePurpose":"Poster"}]}]}]}
            """;

        using var harness = new Harness(
            new StubCatalogHandler(catalogJson),
            saveInterceptor: new BannerSaveFailureInterceptor());

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping { ProductId = "9NBLGGH4R315", Title = "Test Title", ImageUrl = null });
            await db.SaveChangesAsync();
        }

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var terminal = harness.Notifications.XboxLifecycleEvents().Single(e => e.IsTerminal);
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
        var warning = Assert.Single(harness.Tracker.GetOperation(terminal.OperationId)!.Warnings);
        Assert.Equal("common.notifications.warnings.xboxStepsFailed", warning.StageKey);
        Assert.Equal(1, warning.Context["count"]);
    }

    [Fact]
    public async Task ABannerLookupTheCatalogRefusesEndsTheRefreshWithAStepWarningAsync()
    {
        // A refused lookup stores nothing, so unless it counts as failed this signed-out run reads as skipped.
        using var harness = new Harness(new StubCatalogHandler("{}") { Status = HttpStatusCode.ServiceUnavailable });

        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping { ProductId = "9NBLGGH4R315", Title = "Test Title", ImageUrl = null });
            await db.SaveChangesAsync();
        }

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var terminal = harness.Notifications.XboxLifecycleEvents().Single(e => e.IsTerminal);
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        Assert.NotEqual("signalr.xboxMapping.skippedNotSignedIn", terminal.StageKey);
        var warning = Assert.Single(harness.Tracker.GetOperation(terminal.OperationId)!.Warnings);
        Assert.Equal("common.notifications.warnings.xboxStepsFailed", warning.StageKey);
        Assert.Equal(1, warning.Context["count"]);
    }

    [Fact]
    public async Task ABannerLookupTheCatalogRefusesAfterSignInLeavesABannerWarningAsync()
    {
        using var auth = new StubDeviceCodeHandler
        {
            TokenBody = """{"access_token":"access-token","refresh_token":"new-refresh"}""",
            CompleteHarvest = true
        };
        using var harness = new Harness(new StubCatalogHandler("{}") { Status = HttpStatusCode.ServiceUnavailable }, auth);
        await using (var db = await harness.DbFactory.CreateDbContextAsync())
        {
            db.XboxGameMappings.Add(new XboxGameMapping { ProductId = "9NBLGGH4R315", Title = "Test Title", ImageUrl = null });
            await db.SaveChangesAsync();
        }
        var owner = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);

        await harness.Service.StartLoginAsync(caller: owner);
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);

        var terminal = Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(OperationStatus.Completed, terminal.Status);
        var warning = Assert.Single(harness.Tracker.GetOperation(terminal.OperationId)!.Warnings);
        Assert.Equal("common.notifications.warnings.xboxBannersNotRefreshed", warning.StageKey);
    }

    /// <summary>
    /// An account whose three games were mapped before is read again, and Xbox leaves the list of games out or sends an
    /// empty one. Without the list the card ends failed after its later steps, and the count and the login stay.
    /// </summary>
    [Theory]
    [InlineData("{}", OperationStatus.Failed, "signalr.xboxMapping.failed", 3)]
    [InlineData(EmptyTitlesBody, OperationStatus.Completed, "signalr.xboxMapping.completed", 0)]
    public async Task ARefreshWithoutTheListOfGamesFailsAndKeepsTheCountAndTheLoginAsync(
        string titles, OperationStatus expectedStatus, string expectedStageKey, int expectedCount)
    {
        using var answers = new HttpMessageInvoker(new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            OwnedProductIds = ThreeOwnedTitles
        });
        bool mapped = false;
        using var auth = new StubHttpMessageHandler((request, cancellationToken) =>
            mapped && request.RequestUri!.ToString().StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal)
                ? Task.FromResult(StubHttpMessageHandler.JsonResponse(titles))
                : answers.SendAsync(request, cancellationToken));
        using var catalog = new StubCatalogHandler(CatalogWithoutBanners);
        using var harness = new Harness(catalog, auth);
        await harness.Service.StartLoginAsync(caller: new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true));
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForAsync(() => !harness.Service.GetAuthStatus().LoginInProgress);
        Assert.Equal(3, harness.AuthStorage.GetAuthData().GamesDiscovered);
        int sentBefore = harness.Notifications.XboxLifecycleEvents().Count;

        mapped = true;
        await harness.Service.RefreshNowAsync();
        await WaitForAsync(() => harness.Notifications.XboxLifecycleEvents().Skip(sentBefore).Any(e => e.IsTerminal));

        List<ProgressSnapshot> events = harness.Notifications.XboxLifecycleEvents().Skip(sentBefore).ToList();
        ProgressSnapshot terminal = Assert.Single(events, e => e.IsTerminal);
        Assert.Equal(expectedStatus, terminal.Status);
        Assert.Equal(expectedStageKey, terminal.StageKey);
        Assert.Contains(events, e => e.StageKey == "signalr.xboxMapping.resolving");
        Assert.Contains(events, e => e.StageKey == "signalr.xboxMapping.backfilling");
        Assert.Empty(harness.Tracker.GetOperation(terminal.OperationId)!.Warnings);
        Assert.Equal(expectedCount, harness.AuthStorage.GetAuthData().GamesDiscovered);
        Assert.Equal(expectedCount, harness.Service.GamesDiscovered);
        Assert.False(string.IsNullOrEmpty(harness.AuthStorage.GetAuthData().RefreshToken));
        Assert.True(harness.Service.IsAuthenticated);
    }

    /// <summary>Fails a save that writes banner art onto an existing mapping, as a database error would; seeding adds rows, so it still saves.</summary>
    private sealed class BannerSaveFailureInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (saving.Context!.ChangeTracker.Entries<XboxGameMapping>().Any(e => e.State == EntityState.Modified))
            {
                throw new DbUpdateException("Banner art could not be saved");
            }

            return base.SavingChangesAsync(saving, result, cancellationToken);
        }
    }

    /// <summary>Answers every request with one canned DisplayCatalog body; with <see cref="HoldFirst"/> the first request waits for <see cref="ReleaseFirst"/>.</summary>
    private sealed class StubCatalogHandler : HttpMessageHandler
    {
        private readonly string _json;
        private readonly TaskCompletionSource _firstReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public StubCatalogHandler(string json) => _json = json;

        public bool HoldFirst { get; init; }

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        /// <summary>Completes once the first request is waiting for the release.</summary>
        public Task FirstReached => _firstReached.Task;

        public void ReleaseFirst() => _firstReleased.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (HoldFirst && Interlocked.Increment(ref _requests) == 1)
            {
                _firstReached.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await _firstReleased.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            };
        }

        protected override void Dispose(bool disposing)
        {
            _firstReleased.TrySetResult();
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("reconnect")]
    public async Task ACancelDuringAnXboxRenewalStoresTheNewLoginAndThenEndsTheRunAsCanceledAsync(string place)
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> run = rig.RunAsync(place);
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);

        await rig.CancelAsync(place);
        rig.Handler.Hold.TrySetResult();

        Assert.Equal("canceled", await run.WaitAsync(RenewalRig.Limit));
        Assert.Equal("renewed-1", rig.StoredToken());
        await rig.AssertLoginIsFreeAsync();
    }

    [Theory]
    [InlineData("refresh", "failed")]
    [InlineData("reconnect", "completed")]
    public async Task AnXboxRenewalWithoutAnAnswerEndsByTheClientsLimitAndGivesTheLoginBackAsync(string place, string expectedEnd)
    {
        using var rig = new RenewalRig(authTimeout: TimeSpan.FromMilliseconds(500));
        rig.Handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.Equal(expectedEnd, await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Equal("original", rig.StoredToken());
        await rig.AssertLoginIsFreeAsync();
    }

    [Fact]
    public async Task AnXboxSignInWhoseAccountCopyCannotBeWrittenEndsSignedInAndTheNextRenewalUsesItAsync()
    {
        using var rig = new RenewalRig();
        rig.Storage.FailNextSave(accountCopy: true);

        XboxDeviceCodeChallenge start = await rig.Service.StartLoginAsync(caller: rig.Owner).WaitAsync(RenewalRig.Limit);
        await WaitForAsync(() => !rig.Service.GetAuthStatus().LoginInProgress);

        XboxMappingAuthStatus status = rig.Service.GetAuthStatus(rig.Owner, start.AttemptId);
        Assert.True(status.IsAuthenticated);
        Assert.Equal(OperationStatus.Completed, status.LoginEnding?.Status);
        Assert.Equal("replacement", rig.StoredToken());
        Assert.NotEqual("original", rig.Storage.GetSavedLogin(rig.Owner.AccountId!.Value).RefreshToken);
        await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);
        Assert.Equal(["replacement"], rig.Handler.SentTokens);
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("refresh")]
    public async Task AnXboxLoginThatCouldNotBeCheckedSaysSoUntilARenewalWorksAsync(string place)
    {
        using var rig = new RenewalRig();
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
        rig.Handler.OnRenewal = () => throw StubHttpMessageHandler.UnreachableException(timeout: true, "login.live.com");

        await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);

        Assert.False(rig.Service.IsAuthenticated);
        Assert.True(rig.Service.GetAuthStatus().LoginUnchecked);
        Assert.NotEmpty(rig.Harness.Notifications.EventsFor(SignalREvents.XboxAuthStatusChanged));

        rig.Handler.OnRenewal = null;
        await rig.RunAsync(place).WaitAsync(RenewalRig.Limit);
        Assert.True(rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
    }

    [Theory]
    [InlineData("refusal")]
    [InlineData("sign-out")]
    [InlineData("sign-in")]
    public async Task ARefusalASignOutAndASignInEndTheUncheckedXboxLoginAsync(string ending)
    {
        using var rig = new RenewalRig();
        rig.Handler.OnRenewal = () => throw StubHttpMessageHandler.UnreachableException(timeout: false, "login.live.com");
        await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);
        Assert.True(rig.Service.GetAuthStatus().LoginUnchecked);

        if (ending == "refusal")
        {
            rig.Handler.OnRenewal = () => throw new ValidationException("refused");
            await rig.RunAsync("reconnect").WaitAsync(RenewalRig.Limit);
        }
        else if (ending == "sign-out") await rig.Service.LogoutAsync(rig.Owner).WaitAsync(RenewalRig.Limit);
        else
        {
            await rig.Service.StartLoginAsync(caller: rig.Owner).WaitAsync(RenewalRig.Limit);
            await WaitForAsync(() => !rig.Service.GetAuthStatus().LoginInProgress);
        }

        Assert.Equal(ending == "sign-in", rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
    }

    [Theory]
    [InlineData("refresh", false, "warned")]
    [InlineData("refresh", true, "completed")]
    [InlineData("reconnect", false, "completed")]
    [InlineData("reconnect", true, "completed")]
    public async Task AnXboxRenewalWhoseSaveFailsKeepsTheNewLoginInForceUntilTheNextSaveWritesItAsync(
        string place, bool accountCopy, string expectedEnd)
    {
        using var rig = new RenewalRig();
        rig.Storage.FailNextSave(accountCopy);

        Assert.Equal(expectedEnd, await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.True(rig.Service.IsAuthenticated);
        Assert.False(rig.Service.GetAuthStatus().LoginUnchecked);
        Assert.Equal("renewed-1", rig.Storage.GetAuthData().RefreshToken);
        // The account's own copy is written after the main file.
        Assert.Equal(accountCopy ? "renewed-1" : "original", rig.StoredToken());
        if (place == "reconnect") Assert.NotEmpty(rig.Harness.Notifications.EventsFor(SignalREvents.XboxAuthStatusChanged));

        // The next run sends the kept token, never the spent one, and its save writes the answer.
        Assert.Equal("completed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));
        Assert.Equal(["original", "renewed-1"], rig.Handler.SentTokens);
        Assert.Equal("renewed-2", rig.StoredToken());
    }

    [Theory]
    [InlineData("refresh", false, "canceled")]
    [InlineData("refresh", true, "canceled")]
    [InlineData("reconnect", false, "completed")]
    [InlineData("reconnect", true, "completed")]
    public async Task AnXboxLoginThatIsRemovedOrReplacedDuringItsRenewalGetsNothingFromTheAnswerAsync(
        string place, bool otherAccount, string expectedEnd)
    {
        using var rig = new RenewalRig();
        rig.Handler.OnRenewal = () =>
        {
            if (otherAccount) rig.SaveLogin("other", "other-xuid");
            else rig.Storage.ClearAuthData();
        };

        Assert.Equal(expectedEnd, await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Equal(otherAccount ? "other" : null, rig.StoredToken());
        Assert.Equal(0, rig.Storage.GetAuthData().GamesDiscovered);
        await rig.AssertLoginIsFreeAsync();
    }

    /// <summary>The stop is the host's: it announces the end first and then stops the service on its own token.</summary>
    [Theory]
    [InlineData("refresh", true)]
    [InlineData("refresh", false)]
    [InlineData("reconnect", true)]
    [InlineData("reconnect", false)]
    public async Task AStopOfTheAppWaitsAtMostFiveSecondsForAnXboxRenewalAsync(string place, bool answered)
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>? reconnect = null;
        if (place == "refresh") await rig.Service.StartAsync(CancellationToken.None);
        else reconnect = rig.RunAsync(place);
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);
        using var host = new CancellationTokenSource();
        host.CancelAfter(TimeSpan.FromSeconds(30));
        DateTime startedUtc = DateTime.UtcNow;

        rig.Lifetime.StopApplication();
        Task stop = rig.Service.StopAsync(host.Token);
        if (answered)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.False(stop.IsCompleted, "the service stopped without waiting for the answer");
            rig.Handler.Hold.TrySetResult();
        }
        await stop.WaitAsync(RenewalRig.Limit);

        TimeSpan took = DateTime.UtcNow - startedUtc;
        Assert.True(took < TimeSpan.FromSeconds(9), $"the stop took {took}");
        Assert.False(host.IsCancellationRequested);
        Assert.Equal(answered ? "renewed-1" : "original", rig.StoredToken());
        Assert.Equal("canceled", reconnect is null ? rig.LastRunStatus() : await reconnect.WaitAsync(RenewalRig.Limit));
    }

    [Fact]
    public async Task AnXboxRefreshThatWaitsForAContainerSaysSoAndSendsTheTokenTheContainerLeftAsync()
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Task<string> run = rig.RunAsync("refresh");
        await rig.WaitForTheWaitingTextAsync();
        Assert.Empty(rig.Handler.SentTokens);

        Assert.NotNull(rig.Storage.TryUpdateAuth(
            rig.Storage.IntegrationVersion, auth => auth.RefreshToken = "left-by-container", null, container));
        await container.DisposeAsync();

        Assert.Equal("completed", await run.WaitAsync(RenewalRig.Limit));
        Assert.Equal(["left-by-container"], rig.Handler.SentTokens);
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(3, rig.Storage.GetAuthData().GamesDiscovered);
        Assert.Equal(3, rig.Service.GamesDiscovered);
        List<ProgressSnapshot> events = rig.Harness.Notifications.XboxLifecycleEvents();
        int waiting = events.FindIndex(sent => sent.StageKey == RenewalRig.WaitingStage);
        Assert.Equal(20, events[waiting].PercentComplete);
        Assert.Equal("signalr.xboxMapping.collecting", events[waiting + 1].StageKey);
    }

    [Fact]
    public async Task AContainerThatAsksDuringAnXboxRenewalWaitsAndGetsTheNewLoginWhileTheStatusAnswersAtOnceAsync()
    {
        using var rig = new RenewalRig();
        rig.Handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> run = rig.RunAsync("refresh");
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);

        Task<IntegrationLease> container = rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Assert.False(container.IsCompleted);
        XboxMappingAuthStatus status = await Task.Run(() => rig.Service.GetAuthStatus(rig.Owner)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(status.IsAuthenticated);
        rig.Handler.Hold.TrySetResult();

        await using (IntegrationLease lease = await container.WaitAsync(RenewalRig.Limit))
            Assert.Equal("renewed-1", rig.Storage.GetIntegrationLogin(lease).RefreshToken);
        Assert.Equal("completed", await run.WaitAsync(RenewalRig.Limit));
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("reconnect")]
    public async Task ACancelEndsTheWaitForTheXboxLoginAsync(string place)
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Task<string> run = rig.RunAsync(place);
        if (place == "refresh") await rig.WaitForTheWaitingTextAsync();
        Assert.False(run.IsCompleted);

        await rig.CancelAsync(place);

        Assert.Equal("canceled", await run.WaitAsync(RenewalRig.Limit));
        Assert.Empty(rig.Handler.SentTokens);
        await container.DisposeAsync();
        await rig.AssertLoginIsFreeAsync();
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("reconnect")]
    public async Task NoXboxTokenIsSentWhileASignInIsPendingAsync(string place)
    {
        using var rig = new RenewalRig();
        IntegrationLogin pending = await rig.Storage.BeginIntegrationLoginAsync(rig.Owner);

        Assert.Equal("completed", await rig.RunAsync(place).WaitAsync(RenewalRig.Limit));

        Assert.Empty(rig.Handler.SentTokens);
        Assert.Equal("original", rig.StoredToken());
        Assert.True(rig.Storage.IsIntegrationLoginCurrent(pending));
    }

    [Theory]
    [InlineData("refresh", true, "canceled")]
    [InlineData("refresh", false, "canceled")]
    [InlineData("reconnect", true, "completed")]
    [InlineData("reconnect", false, "completed")]
    public async Task AnXboxSignOutWhileTheLoginIsWaitedForEndsAndSoDoesTheRunAsync(string place, bool signOutFirst, string expectedEnd)
    {
        using var rig = new RenewalRig();
        IntegrationLease container = await rig.Storage.AcquireIntegrationLoginAsync(rig.Owner);
        Task? signOut = signOutFirst ? rig.Service.LogoutAsync(rig.Owner) : null;
        Task<string> run = rig.RunAsync(place);
        if (place == "refresh") await rig.WaitForTheWaitingTextAsync();
        signOut ??= rig.Service.LogoutAsync(rig.Owner);
        await container.DisposeAsync();

        await signOut.WaitAsync(RenewalRig.Limit);
        Assert.Equal(expectedEnd, await run.WaitAsync(RenewalRig.Limit));
        // Whoever asked first gets the login first; after the sign-out no token is sent.
        Assert.Equal(signOutFirst ? 0 : 1, rig.Handler.SentTokens.Count);
        Assert.Null(rig.StoredToken());
        Assert.False(rig.Service.IsAuthenticated);
    }

    [Fact]
    public async Task AnXboxSignInThatEndsDuringARenewalIsOverAtOnceAndItsCountAndTheNewLoginAreBothKeptAsync()
    {
        using var rig = new RenewalRig();
        var titles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var titlesRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler.OnTitles = async () =>
        {
            titlesRead.TrySetResult();
            await titles.Task;
        };
        await rig.Service.StartLoginAsync(caller: rig.Owner);
        await titlesRead.Task.WaitAsync(RenewalRig.Limit);
        rig.Handler.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> reconnect = rig.RunAsync("reconnect");
        await rig.Handler.Reached.Task.WaitAsync(RenewalRig.Limit);
        Assert.Equal(["replacement"], rig.Handler.SentTokens);

        titles.TrySetResult();
        await rig.Harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => !rig.Service.GetAuthStatus().LoginInProgress);
        Assert.False(reconnect.IsCompleted, "the sign-in ended only after Microsoft had answered the renewal");
        rig.Handler.Hold.TrySetResult();

        Assert.Equal("completed", await reconnect.WaitAsync(RenewalRig.Limit));
        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(3, rig.Storage.GetAuthData().GamesDiscovered);
        Assert.Equal(3, rig.Service.GamesDiscovered);
    }

    [Fact]
    public async Task ACountASignInStoresDuringTheRenewalLetsTheXboxRefreshGoOnAsync()
    {
        using var rig = new RenewalRig();
        rig.Handler.OnRenewal = () => rig.Storage.UpdateAuthData(
            stored => stored.GamesDiscovered = 7, expectedReleaseVersion: rig.Storage.IntegrationReleaseVersion);

        Assert.Equal("completed", await rig.RunAsync("refresh").WaitAsync(RenewalRig.Limit));

        Assert.Equal("renewed-1", rig.StoredToken());
        Assert.Equal(3, rig.Storage.GetAuthData().GamesDiscovered);
    }

    /// <summary>A signed-in Xbox whose reconnect and refresh both renew the saved login.</summary>
    internal sealed class RenewalRig : IDisposable
    {
        public const string WaitingStage = "common.notifications.operationWaiting";
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        private readonly CancellationTokenSource _cancel = new();
        private readonly string _deviceKey;

        public RenewalRig(TimeSpan? authTimeout = null)
        {
            using (XblRequestSigner signer = XblRequestSigner.CreateNew()) _deviceKey = signer.ExportPkcs8Base64();
            Harness = new Harness(
                new StubCatalogHandler(CatalogWithoutBanners),
                Handler,
                createStorage: (paths, encryption) =>
                {
                    ReadStored = () => new XboxAuthStorageService(
                        NullLogger<XboxAuthStorageService>.Instance, paths, encryption).GetAuthData().RefreshToken;
                    return new FailingXboxStorage(paths, encryption);
                },
                lifetime: Lifetime,
                authTimeout: authTimeout);
            SaveLogin("original", "xuid");
            Field("_isAuthenticated").SetValue(Service, true);
        }

        public IntegrationCaller Owner { get; } = new(Guid.NewGuid(), Guid.NewGuid(), true);
        public XboxRenewalHandler Handler { get; } = new();
        public OperationRepairTests.HostLifetime Lifetime { get; } = new();
        public Harness Harness { get; }
        public XboxCatalogMappingService Service => Harness.Service;
        public FailingXboxStorage Storage => (FailingXboxStorage)Harness.AuthStorage;
        private Func<string?>? ReadStored { get; set; }

        /// <summary>The token a new process reads from the login file.</summary>
        public string? StoredToken() => ReadStored!();

        public void SaveLogin(string refreshToken, string xuid) => Storage.SaveAuthData(new XboxAuthData
        {
            OwnerAccountId = Owner.AccountId,
            RefreshToken = refreshToken,
            DeviceKeyPkcs8 = _deviceKey,
            Xuid = xuid
        });

        /// <summary>Runs one of the two places and says how it ended.</summary>
        public async Task<string> RunAsync(string place)
        {
            try
            {
                if (place == "refresh")
                {
                    await Service.RefreshNowAsync(cancellationToken: _cancel.Token);
                    return LastRunStatus();
                }
                Field("_isAuthenticated").SetValue(Service, false);
                await (Task)typeof(XboxCatalogMappingService)
                    .GetMethod("TryAutoReconnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Service, null)!;
                return "completed";
            }
            catch (Exception ex) when (ex is OperationCanceledException)
            {
                return place == "refresh" ? LastRunStatus() : "canceled";
            }
        }

        /// <summary>The last card's status, or "warned" when it is completed with a warning.</summary>
        public string LastRunStatus()
        {
            OperationRun last = EpicRefusedRequestTests.LastRun(Harness.Tracker);
            return last.Status == "completed" && last.Warnings.Count > 0 ? "warned" : last.Status;
        }

        /// <summary>The refresh ends by its own token, the reconnect by the service's stop.</summary>
        public Task CancelAsync(string place) =>
            place == "refresh" ? _cancel.CancelAsync() : ((CancellationTokenSource)Field("_shutdownCts").GetValue(Service)!).CancelAsync();

        public Task WaitForTheWaitingTextAsync() =>
            WaitForAsync(() => Harness.Notifications.XboxLifecycleEvents().Any(sent => sent.StageKey == WaitingStage));

        public async Task AssertLoginIsFreeAsync()
        {
            await using IntegrationLease free = await Storage.BeginIntegrationReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        private static FieldInfo Field(string name) =>
            typeof(XboxCatalogMappingService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

        public void Dispose()
        {
            Handler.Hold?.TrySetResult();
            Harness.Dispose();
            _cancel.Dispose();
        }
    }

    /// <summary>Answers each renewal with a new token and leaves every other request to a complete account of three games.</summary>
    internal sealed class XboxRenewalHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _answers = new(new StubDeviceCodeHandler
        {
            TokenBody = ApprovedTokenBody,
            CompleteHarvest = true,
            OwnedProductIds = ThreeOwnedTitles
        });

        public List<string> SentTokens { get; } = [];
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A renewal waits for this before it is answered, as long as its connection is not given up.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public Action? OnRenewal { get; set; }

        public Func<Task>? OnTitles { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            if (url.StartsWith(XboxAuthConstants.TitleHubBaseUrl, StringComparison.Ordinal) && OnTitles is not null) await OnTitles();
            if (url == XboxAuthConstants.TokenUrl)
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (body.Contains("grant_type=refresh_token", StringComparison.Ordinal))
                {
                    SentTokens.Add(StubHttpMessageHandler.SentRefreshToken(body));
                    int renewal = SentTokens.Count;
                    OnRenewal?.Invoke();
                    Reached.TrySetResult();
                    // TaskCompletionSource.Task takes no token
                    if (Hold is not null) await Hold.Task.WaitAsync(cancellationToken);
                    return StubHttpMessageHandler.JsonResponse($$"""{"access_token":"access","refresh_token":"renewed-{{renewal}}"}""");
                }
            }
            return await _answers.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            _answers.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class FailingXboxStorage(IPathResolver paths, SecureStateEncryptionService encryption)
        : XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption)
    {
        private bool? _failNext;

        /// <summary>The next write of the main login file, or of the account's own copy, fails once.</summary>
        public void FailNextSave(bool accountCopy) => _failNext = accountCopy;

        protected override PersistedXboxAuthData SaveFile(string path, XboxAuthData login, bool savedLogin = false)
        {
            if (_failNext != savedLogin) return base.SaveFile(path, login, savedLogin);
            _failNext = null;
            throw new IOException("Injected write failure");
        }
    }

    /// <summary>The schedule loop runs one refresh at once, so a stop meets it the way the host's stop does.</summary>
    private sealed class OneRunXboxService(
        IServiceScopeFactory scopes, XboxMappingService mapping, XboxAuthClient client, XboxAuthStorageService storage,
        ISignalRNotificationService notifications, IUnifiedOperationTracker tracker, IStateService state)
        : XboxCatalogMappingService(NullLogger<XboxCatalogMappingService>.Instance, scopes, mapping, client, storage, notifications, tracker, state)
    {
        protected override Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => ExecuteWorkAsync(stoppingToken);
    }

    internal sealed class Harness : IDisposable
    {
        private readonly string _root;
        private readonly HttpClient _authHttp;
        private readonly HttpClient _apiHttp;

        public RecordingNotifications Notifications { get; }
        public UnifiedOperationTracker Tracker { get; }
        public XboxCatalogMappingService Service { get; }
        public XboxAuthStorageService AuthStorage { get; }

        /// <summary>Exposed so a test can seed rows the run is expected to act on.</summary>
        public TestDbContextFactory DbFactory { get; }

        /// <param name="catalogHandler">Stub responder for the public DisplayCatalog lookup that banner
        /// backfill makes. Left null the run reaches the real endpoint and stores nothing, which is what
        /// every pre-existing test here wants.</param>
        /// <param name="authHandler">Stub responder for the MSA device-code endpoints, so a login can be
        /// driven without a Microsoft account. Left null nothing in the harness starts a login.</param>
        /// <param name="saveInterceptor">Runs on every database save, so a test can make one save fail the way a
        /// database error would. Left null every save succeeds.</param>
        /// <param name="database">The database the run reads and writes, for a pass that needs a real one (the
        /// rename runs a bulk update the in-memory provider cannot). Left null each harness gets its own in-memory database.</param>
        /// <param name="createDaemon">Makes the Xbox daemon service a refresh also reads, over the harness's own
        /// mapping service. Left null no daemon service is registered.</param>
        /// <param name="createStorage">Makes the store of the saved login, so a test can make its read fail. Left null
        /// it is the app's own.</param>
        /// <param name="lifetime">The app's lifetime, for a test that stops the app; the service then runs one refresh as
        /// soon as it is started. Left null none is registered.</param>
        /// <param name="authTimeout">The limit of a request to Microsoft. Left null it is the client's own.</param>
        public Harness(
            HttpMessageHandler? catalogHandler = null,
            HttpMessageHandler? authHandler = null,
            SaveChangesInterceptor? saveInterceptor = null,
            DbContextOptions<AppDbContext>? database = null,
            Func<XboxMappingService, XboxPrefillDaemonService>? createDaemon = null,
            Func<IPathResolver, SecureStateEncryptionService, XboxAuthStorageService>? createStorage = null,
            IHostApplicationLifetime? lifetime = null,
            TimeSpan? authTimeout = null)
        {
            _apiHttp = catalogHandler is null ? new HttpClient() : new HttpClient(catalogHandler);
            _authHttp = authHandler is null ? new HttpClient() : new HttpClient(authHandler);
            if (authTimeout is { } limit) _authHttp.Timeout = limit;
            _root = Path.Combine(Path.GetTempPath(), $"xbox_sched_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);

            Notifications = new RecordingNotifications();
            Tracker = new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                NullLogger<UnifiedOperationTracker>.Instance);

            var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = _root;

            var dataProtection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_root, "dp-keys")));
            var apiKeyService = new ApiKeyService(
                NullLogger<ApiKeyService>.Instance,
                new ConfigurationBuilder().Build(),
                pathResolver);
            var encryption = new SecureStateEncryptionService(
                dataProtection,
                apiKeyService,
                NullLogger<SecureStateEncryptionService>.Instance);

            AuthStorage = createStorage?.Invoke(pathResolver, encryption) ?? new XboxAuthStorageService(
                NullLogger<XboxAuthStorageService>.Instance,
                pathResolver,
                encryption);
            var authClient = new XboxAuthClient(_authHttp, NullLogger<XboxAuthClient>.Instance);
            var apiClient = new XboxApiDirectClient(_apiHttp, NullLogger<XboxApiDirectClient>.Instance);

            var dbOptions = database is null
                ? new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"xbox_sched_{Guid.NewGuid():N}")
                : new DbContextOptionsBuilder<AppDbContext>(database);
            if (saveInterceptor is not null) dbOptions.AddInterceptors(saveInterceptor);
            DbFactory = new TestDbContextFactory(dbOptions.Options);
            var mappingService = new XboxMappingService(
                DbFactory,
                Notifications,
                apiClient,
                NullLogger<XboxMappingService>.Instance);

            // Without a daemon the provider stays empty, so ResolveDaemonService returns null.
            var services = new ServiceCollection();
            if (createDaemon is not null) services.AddSingleton(createDaemon(mappingService));
            if (lifetime is not null) services.AddSingleton(lifetime);
            var scopeFactory = services.BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>();

            // Null-returning state proxy: no saved interval / run-on-startup / notification-mode overrides.
            var stateService = DispatchProxy.Create<IStateService, NullStateServiceProxy>();

            Service = lifetime is null
                ? new XboxCatalogMappingService(
                    NullLogger<XboxCatalogMappingService>.Instance,
                    scopeFactory,
                    mappingService,
                    authClient,
                    AuthStorage,
                    Notifications,
                    Tracker,
                    stateService)
                : new OneRunXboxService(scopeFactory, mappingService, authClient, AuthStorage, Notifications, Tracker, stateService);
        }

        public void Dispose()
        {
            Service.Dispose();
            _authHttp.Dispose();
            _apiHttp.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    internal sealed record ProgressSnapshot(
        Guid OperationId, double PercentComplete, bool IsTerminal, OperationStatus Status, bool Success, string StageKey);

    internal sealed class RecordingNotifications : ISignalRNotificationService
    {
        private readonly object _sync = new();
        private readonly List<(string EventName, object? Data)> _events = new();

        public TaskCompletionSource TerminalRecorded { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Runs as an event is sent, so a test reads the sign-in's status the way a browser does when the event arrives.</summary>
        public Action<string>? OnNotify { get; set; }

        public Task NotifyAllAsync(string eventName, object? data = null)
        {
            OnNotify?.Invoke(eventName);
            bool terminal;
            lock (_sync)
            {
                _events.Add((eventName, data));
                terminal = eventName == SignalREvents.XboxMappingComplete;
            }

            if (terminal)
            {
                TerminalRecorded.TrySetResult();
            }

            return Task.CompletedTask;
        }

        /// <summary>The raw payloads recorded for one event name, so a test can assert on fields the
        /// lifecycle snapshot below drops.</summary>
        public List<object?> EventsFor(string eventName)
        {
            lock (_sync)
            {
                return _events.Where(e => e.EventName == eventName).Select(e => e.Data).ToList();
            }
        }

        public List<ProgressSnapshot> XboxLifecycleEvents()
        {
            lock (_sync)
            {
                return _events
                    .Where(e => e.Data != null && e.EventName is
                        SignalREvents.XboxMappingStarted or
                        SignalREvents.XboxMappingProgress or
                        SignalREvents.XboxMappingComplete)
                    .Select(e => e.Data switch
                    {
                        ScheduledRunStartedEvent started => new ProgressSnapshot(
                            started.OperationId,
                            0,
                            false,
                            OperationStatus.Running,
                            false,
                            started.StageKey),
                        ScheduledRunProgressEvent progress => new ProgressSnapshot(
                            progress.OperationId,
                            progress.PercentComplete,
                            false,
                            OperationStatus.Running,
                            false,
                            progress.StageKey),
                        ScheduledRunCompleteEvent complete => new ProgressSnapshot(
                            complete.OperationId,
                            complete.PercentComplete,
                            true,
                            complete.Status,
                            complete.Success,
                            complete.StageKey),
                        _ => throw new InvalidOperationException("Unexpected Xbox lifecycle payload")
                    })
                    .ToList();
            }
        }

        // Unused transport surface for this test - every path is a no-op.
        public void NotifyAllFireAndForget(string eventName, object? data = null) { }
        public Task NotifyOperationFailedAsync(string eventName, IOperationComplete failedEvent) => NotifyAllAsync(eventName, failedEvent);
        public Task SendToPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToEpicPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToBattleNetPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToRiotPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task SendToXboxPrefillClientRawAsync(string connectionId, string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyAdminAsync(string eventName, object? data = null) => NotifyAllAsync(eventName, data);
        public Task NotifyAdminAsync(string eventName, object? body, bool mainAdminOnly) => Task.CompletedTask;
        public Task NotifySessionAsync(string eventName, object? body, SessionAudience audience) => Task.CompletedTask;
        public Task NotifyGuestAsync(string eventName, object? data = null) => Task.CompletedTask;
        public Task NotifyGroupAsync(string groupName, string eventName, object? data = null) => Task.CompletedTask;
    }

    private class PathResolverProxy : DispatchProxy
    {
        public string Root { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod.Name == nameof(IPathResolver.ResolvePath))
            {
                var path = (string)args![0]!;
                return Path.IsPathRooted(path) ? path : Path.Combine(Root, path);
            }

            if (targetMethod.Name == nameof(IPathResolver.NormalizePath))
            {
                return (string)args![0]!;
            }

            if (targetMethod.ReturnType == typeof(string))
            {
                return Path.Combine(Root, targetMethod.Name);
            }

            if (targetMethod.ReturnType == typeof(bool))
            {
                return true;
            }

            if (targetMethod.ReturnType == typeof(int))
            {
                return 0;
            }

            return null;
        }
    }

    [Theory]
    [InlineData(OperationStatus.Queued, "queued")]
    [InlineData(OperationStatus.Completed, "completed")]
    [InlineData(OperationStatus.Canceled, "canceled")]
    [InlineData(OperationStatus.Failed, "failed")]
    public void AuthStateStatusKeepsItsWireSpelling(OperationStatus status, string expected)
    {
        // The frontend matches this event's status against a union of lowercase literals, so the
        // enum has to serialize to the same four words the login flow used to send as raw strings.
        // Options mirror the hub's AddJsonProtocol registration in Program.cs.
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
        };

        var json = JsonSerializer.Serialize(
            new SignalRNotifications.XboxMappingAuthStateChanged(Guid.NewGuid(), status, "signalr.xbox.mapping.completed"),
            options);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, document.RootElement.GetProperty("status").GetString());
    }

    // Returns null/default for every IStateService member; the constructor only reads the three
    // per-service override getters, which must be absent (null) so no saved override is applied.
    private class NullStateServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }
}
