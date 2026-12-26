using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Core.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A container that ends a sign-in names its reason twice: in the state it pushes, and in its answer to the status the
/// app reads. The person reads that reason whichever of the two comes first, and also when the push never comes.
/// </summary>
public sealed class PrefillSignInReasonTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    // What a status names besides the refusal's reason. Any other text the app reads from a status is that reason.
    private static readonly string[] _otherStatusTexts =
        ["type", "status", "message", "errorCode", "reasonCode", "displayName", "accountDisplayName", "daemonInstanceId"];

    public enum PushArrives
    {
        BeforeTheRefusal,
        BeforeTheStatusAnswer,
        AfterTheStatusAnswer
    }

    [Theory]
    [InlineData("login-file-unreadable", "auth-lost", "auth-lost", "errors.prefill.loginFileUnreadable")]
    [InlineData("too-many-attempts", "login-failed", null, "errors.steam.tooManyAttempts")]
    public async Task ARefusedSavedLoginNamesTheContainersReasonInEveryOrderAsync(
        string reason, string pushedCode, string? statusCode, string expectedKey)
    {
        var wrong = new List<string>();
        foreach (PushArrives push in Enum.GetValues<PushArrives>())
        {
            (string? answered, string? ending) = await RefuseSavedLoginAsync(push, reason, pushedCode, statusCode);
            if (answered != expectedKey)
            {
                wrong.Add($"push {push}: the answer to the click names {answered}");
            }
            if (ending != expectedKey)
            {
                wrong.Add($"push {push}: the ended sign-in names {ending}");
            }
        }

        Assert.True(wrong.Count == 0, $"the container refused with {reason}, so the person has to read {expectedKey}, but: "
            + string.Join("; ", wrong));
    }

    /// <summary>
    /// The container pushes its reason and the connection drops before it answers the saved login. The person already has
    /// the reason, so the click is not answered with the lost connection.
    /// </summary>
    [Theory]
    [InlineData("login-file-unreadable", "auth-lost", "errors.prefill.loginFileUnreadable")]
    [InlineData("too-many-attempts", "login-failed", "errors.steam.tooManyAttempts")]
    public async Task AReasonPushedBeforeTheConnectionDropsIsTheAnswerToTheClickAsync(
        string reason, string pushedCode, string expectedKey)
    {
        (string? answered, string? ending) = await RefuseSavedLoginAsync(
            PushArrives.BeforeTheRefusal, reason, pushedCode, statusCode: null, connectionDrops: true);

        Assert.True(answered == expectedKey && ending == expectedKey,
            $"the container pushed {reason} before its connection dropped, so the person has to read {expectedKey}, but the "
            + $"answer to the click names {answered ?? "no reason"} and the ended sign-in names {ending ?? "no reason"}");
    }

    /// <summary>
    /// A typed Log in ends with no push and no question, and only the container's status names why. The app reads the
    /// status twice before it gives up, and either read can be the first that names the reason.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam, "login-file-unreadable", "auth-lost", "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Steam, "too-many-attempts", null, "errors.steam.tooManyAttempts")]
    [InlineData(PrefillPlatform.Epic, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Xbox, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    public async Task ATypedLogInWithoutAPushNamesTheReasonOfTheStatusAnswerAsync(
        PrefillPlatform platform, string reason, string? statusCode, string expectedKey)
    {
        var wrong = new List<string>();
        foreach (int firstReadWithReason in new[] { 1, 2 })
        {
            var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
            var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true };
            int reads = 0;
            client.StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                client.StartLoginCallCount > 0 && ++reads >= firstReadWithReason
                    ? StatusAnswer(statusCode, reason)
                    : StatusAnswer(errorCode: null, reason: null));
            (PrefillDaemonServiceBase daemon, DaemonSession session, _) = PrefillLoginStateTests.NewSession(platform, client, tracker);

            string? answered = await AnswerToTheClickAsync(
                daemon, session, daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId));
            string? ending = session.LastLoginEnding?.StageKey;
            if (answered != expectedKey || ending != expectedKey)
            {
                wrong.Add($"reason from status read {firstReadWithReason} on: the answer to the click names "
                    + $"{answered ?? "no reason"} and the ended sign-in names {ending ?? "no reason"}");
            }
        }

        Assert.True(wrong.Count == 0, $"the {platform} container's status says {reason}, so the person has to read {expectedKey}, "
            + $"but: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The app holds the container as signed in and cannot read its status, so no sign-in is known to run there. "Use my
    /// saved login" says that the container disconnected.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task ASavedLoginForAContainerThatCannotBeReadSaysItDisconnectedAsync(PrefillPlatform platform)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var client = new ScriptedLoginDaemonClient { StatusHandler = _ => Task.FromResult<DaemonStatus?>(null) };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = PrefillLoginStateTests.NewSession(platform, client, tracker);
        if (platform == PrefillPlatform.Steam)
        {
            // The Steam container of the other tests has no saved login to offer.
            var steam = new PrefillContainerOrchestrationTests.TestSteamDaemon(
                PrefillLoginRunTests.NewDeps(tracker), new RecordingContainerGateway())
            {
                HeldSavedLogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            steam.InjectSession(session);
            daemon = steam;
        }
        session.AuthState = DaemonAuthState.Authenticated;

        string? answered = await AnswerToTheClickAsync(daemon, session, DaemonTestMethods.StartSavedLoginAsync(daemon, session));

        Assert.Equal(0, client.StartLoginCallCount);
        Assert.True(answered == "prefill.persistent.loginDisconnected",
            $"no sign-in runs on the {platform} container and its status cannot be read, but the answer to the click names "
            + (answered ?? "no reason"));
    }

    /// <summary>The key the page reads as the answer to a Log in that did not sign in.</summary>
    private static async Task<string?> AnswerToTheClickAsync(
        PrefillDaemonServiceBase daemon, DaemonSession session, Task<CredentialChallenge?> click)
    {
        try
        {
            Assert.Null(await click.WaitAsync(_limit));
        }
        catch (ApiException refusal)
        {
            return refusal.StageKey;
        }
        (_, ErrorResponse? answer) = await daemon.ResolveStartWithoutChallengeAsync(session, loginCommandDispatched: true);
        return answer?.StageKey;
    }

    /// <summary>The keys that the answer to the click and the ended sign-in name.</summary>
    private static async Task<(string? Answered, string? Ending)> RefuseSavedLoginAsync(
        PushArrives pushArrives, string reason, string pushedCode, string? statusCode, bool connectionDrops = false)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        (_, DaemonSession session) = PrefillLoginRunTests.CreateSessionWithClient(tracker, Guid.NewGuid(), isPersistent: true);
        var refusal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var daemon = new PrefillContainerOrchestrationTests.TestSteamDaemon(
            PrefillLoginRunTests.NewDeps(tracker), new RecordingContainerGateway())
        {
            HeldSavedLogin = refusal,
            SavedLoginAccepted = false
        };
        var statusRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptedLoginDaemonClient
        {
            StatusHandler = async _ =>
            {
                if (!daemon.SavedLoginEntered.Task.IsCompleted)
                {
                    return StatusAnswer(errorCode: null, reason: null);
                }
                if (connectionDrops)
                {
                    return null;
                }
                statusRead.TrySetResult();
                await statusAnswer.Task;
                return StatusAnswer(statusCode, reason);
            }
        };
        session.Client = client;
        daemon.InjectSession(session);
        DaemonTestMethods.ApplyStatusPushes(daemon, session);
        Task PushAsync() => client.RaiseStatusAsync(new DaemonStatus
        {
            Status = "awaiting-login",
            Message = "The container text.",
            ErrorCode = pushedCode,
            ReasonCode = reason
        });

        Task<CredentialChallenge?> click = DaemonTestMethods.StartSavedLoginAsync(daemon, session);
        await daemon.SavedLoginEntered.Task.WaitAsync(_limit);
        if (pushArrives == PushArrives.BeforeTheRefusal)
        {
            await PushAsync();
        }
        if (connectionDrops)
        {
            refusal.SetException(new IOException("The daemon connection was lost."));
        }
        else
        {
            refusal.SetResult();
        }
        if (pushArrives == PushArrives.BeforeTheStatusAnswer)
        {
            await statusRead.Task.WaitAsync(_limit);
            await PushAsync();
        }
        statusAnswer.SetResult();
        string? answered = await AnswerToTheClickAsync(daemon, session, click);
        if (pushArrives == PushArrives.AfterTheStatusAnswer)
        {
            await PushAsync();
        }

        Assert.Equal(OperationStatus.Failed, session.LastLoginEnding?.Status);
        return (answered, session.LastLoginEnding?.StageKey);
    }

    /// <summary>
    /// The connection drops while the container still signs in, and the push with the reason is lost with it. The status
    /// the app reads afterwards is the only place that names the reason.
    /// </summary>
    [Theory]
    [InlineData(PrefillPlatform.Steam, false, "login-file-unreadable", "auth-lost", "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Steam, false, "too-many-attempts", null, "errors.steam.tooManyAttempts")]
    [InlineData(PrefillPlatform.Epic, false, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Epic, true, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Xbox, false, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    [InlineData(PrefillPlatform.Xbox, true, "login-file-unreadable", null, "errors.prefill.loginFileUnreadable")]
    public async Task ASignInWhosePushWasLostNamesTheReasonOfTheStatusAnswerAsync(
        PrefillPlatform platform, bool savedLogin, string reason, string? statusCode, string expectedKey)
    {
        var tracker = new UnifiedOperationTracker(null!, NullLogger<UnifiedOperationTracker>.Instance);
        var signingInRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool dropped = false;
        var client = new ScriptedLoginDaemonClient { NeverAuthenticates = true, HoldStartLogin = !savedLogin };
        client.StatusHandler = _ =>
        {
            if (Volatile.Read(ref dropped))
            {
                return Task.FromResult<DaemonStatus?>(StatusAnswer(statusCode, reason));
            }
            bool signingIn = client.StartLoginCallCount > 0;
            if (signingIn)
            {
                signingInRead.TrySetResult();
            }
            return Task.FromResult<DaemonStatus?>(StatusAnswer(errorCode: null, reason: null, signingIn));
        };
        (PrefillDaemonServiceBase daemon, DaemonSession session, _) = PrefillLoginStateTests.NewSession(platform, client, tracker);

        Task<CredentialChallenge?> logIn = savedLogin
            ? DaemonTestMethods.StartSavedLoginAsync(daemon, session)
            : daemon.StartPersistentLoginAsync(session.Id, null, () => { }, session.UserId);
        await (savedLogin ? signingInRead.Task : client.StartLoginEntered.Task).WaitAsync(_limit);
        Volatile.Write(ref dropped, true);
        if (savedLogin)
        {
            await client.RaiseDisconnectedAsync();
            await logIn.WaitAsync(_limit);
        }
        else
        {
            // The page reads the container again after the drop.
            await daemon.GetSessionStatusAsync(session.Id);
        }

        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(session.LastLoginEnding);
        client.ReleaseStartLogin.TrySetResult();
        _ = await Record.ExceptionAsync(() => logIn.WaitAsync(_limit));
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.True(ending.StageKey == expectedKey,
            $"the {platform} container's status answer says {reason}, so the person has to read {expectedKey}, but the "
            + $"ended sign-in (saved login: {savedLogin}) names {ending.StageKey}");
    }

    /// <summary>What the app reads from the container's answer to a status command while nobody is signed in.</summary>
    private static DaemonStatus StatusAnswer(string? errorCode, string? reason, bool signingIn = false)
    {
        var answer = new JsonObject
        {
            ["isLoggedIn"] = false,
            ["isLoggingIn"] = signingIn,
            ["isInitialized"] = false,
            ["errorCode"] = errorCode
        };
        foreach (string name in typeof(DaemonStatus).GetProperties()
            .Where(property => property.PropertyType == typeof(string))
            .Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
            .OfType<string>()
            .Except(_otherStatusTexts))
        {
            answer[name] = reason;
        }
        DaemonStatus status = answer.Deserialize<DaemonStatus>()!;
        status.Status = "not-logged-in";
        return status;
    }
}
