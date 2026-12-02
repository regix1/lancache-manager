using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// <c>ProvideCredentialAsync</c> reads and updates <c>PendingLoginChallenge</c>, <c>UndeliveredPhoneWait</c>,
/// <c>LastConsumedLoginChallengeId</c>, and <c>LastConsumedPhoneApproval</c> under <c>session.PrefillLock</c>,
/// matching <c>PersistentPrefillController.GetChallengeAsync</c>, so a concurrent challenge reread never sees a
/// half-consumed state and every touch of those fields in <c>ProvideCredentialAsync</c> stays inside that lock.
/// </summary>
public sealed class CredentialChallengeLockTests
{
    private const string SessionId = "session-lock";

    [Fact]
    public async Task ProvideCredentialAsync_UpdatesPhoneWaitAndConsumedChallengeFieldsUnderPrefillLockAsync()
    {
        var failures = new List<string>();
        await CheckBehavioralLockHoldAsync(failures);
        CheckSourceLockScopes(failures);

        Assert.True(failures.Count == 0,
            "ProvideCredentialAsync read or wrote phone-wait and consumed-challenge fields outside session.PrefillLock: "
            + string.Join("; ", failures));
    }

    private static async Task CheckBehavioralLockHoldAsync(List<string> failures)
    {
        var (controller, daemon, client) = PersistentLoginSessionPinningTests.CreateControllerWithActiveSession(SessionId);
        var session = daemon.GetSession(SessionId)!;
        session.LoginExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);

        await daemon.InvokeOnCredentialChallengeAsync(session, new CredentialChallenge
        {
            ChallengeId = "phone-wait",
            CredentialType = "device-confirmation",
            ServerPublicKey = "key-phone",
            ExpiresAt = session.LoginExpiresAtUtc.Value
        });

        var shown = await PersistentLoginSessionPinningTests.ReadChallengeAsync(controller, SessionId);
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ProvideCredential = async _ =>
        {
            sendEntered.TrySetResult();
            await releaseSend.Task;
        };

        var lockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(() =>
        {
            lock (session.PrefillLock)
            {
                lockHeld.TrySetResult();
                releaseLock.Task.GetAwaiter().GetResult();
            }
        });
        await lockHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<ActionResult<LancacheManager.Models.MessageOnlyResponse>> provideTask;
        try
        {
            provideTask = Task.Run(() => PersistentLoginSessionPinningTests.ProvideAsync(controller, SessionId, shown, "confirm"));
            var reachedDaemonWhileLocked = await Task.WhenAny(sendEntered.Task, Task.Delay(150)) == sendEntered.Task;
            if (reachedDaemonWhileLocked || session.PendingLoginChallenge is null || session.LastConsumedLoginChallengeId == "phone-wait")
            {
                failures.Add(
                    $"pre-send clear/update ran while another thread held session.PrefillLock "
                    + $"(reachedDaemon={reachedDaemonWhileLocked}, pendingNull={session.PendingLoginChallenge is null}, "
                    + $"lastConsumed={session.LastConsumedLoginChallengeId ?? "null"})");
            }
        }
        finally
        {
            releaseLock.TrySetResult();
            await holder.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var postLockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePostLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postHolder = Task.Run(() =>
        {
            lock (session.PrefillLock)
            {
                postLockHeld.TrySetResult();
                releasePostLock.Task.GetAwaiter().GetResult();
            }
        });
        await postLockHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            releaseSend.TrySetResult();
            var finishedWhileLocked = await Task.WhenAny(provideTask, Task.Delay(150)) == provideTask;
            if (finishedWhileLocked || session.UndeliveredPhoneWait is null)
            {
                failures.Add(
                    $"post-send UndeliveredPhoneWait clear ran while another thread held session.PrefillLock "
                    + $"(finished={finishedWhileLocked}, undeliveredNull={session.UndeliveredPhoneWait is null})");
            }
        }
        finally
        {
            releasePostLock.TrySetResult();
            await postHolder.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.IsType<OkObjectResult>((await provideTask.WaitAsync(TimeSpan.FromSeconds(5))).Result);
    }

    private static void CheckSourceLockScopes(List<string> failures)
    {
        var path = Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(),
            "Api",
            "LancacheManager",
            "Core",
            "Services",
            "Prefill",
            "PrefillDaemonServiceBase.Login.cs");
        var source = File.ReadAllText(path);
        var declaration = source.IndexOf("public virtual async Task ProvideCredentialAsync(", StringComparison.Ordinal);
        Assert.True(declaration >= 0, "ProvideCredentialAsync declaration not found");
        var bodyOpen = source.IndexOf('{', declaration);
        var bodyClose = MatchingBrace(source, bodyOpen);
        var body = source[bodyOpen..(bodyClose + 1)];

        var lockedSpans = FindLockSpans(body, "session.PrefillLock");
        string[] guardedTokens =
        [
            "ClearPendingLoginChallenge(session)",
            "session.UndeliveredPhoneWait",
            "session.LastConsumedLoginChallengeId",
            "session.LastConsumedPhoneApproval"
        ];

        foreach (var token in guardedTokens)
        {
            var searchFrom = 0;
            while (true)
            {
                var hit = body.IndexOf(token, searchFrom, StringComparison.Ordinal);
                if (hit < 0)
                {
                    break;
                }

                var insideLock = lockedSpans.Any(span => hit >= span.Start && hit <= span.End);
                if (!insideLock)
                {
                    var lineNumber = source[..(bodyOpen + hit)].Count(ch => ch == '\n') + 1;
                    failures.Add($"PrefillDaemonServiceBase.Login.cs:{lineNumber} touches `{token}` outside `lock (session.PrefillLock)`");
                }

                searchFrom = hit + token.Length;
            }
        }
    }

    private static List<(int Start, int End)> FindLockSpans(string text, string lockTarget)
    {
        var spans = new List<(int Start, int End)>();
        var needle = $"lock ({lockTarget})";
        var from = 0;
        while (true)
        {
            var pos = text.IndexOf(needle, from, StringComparison.Ordinal);
            if (pos < 0)
            {
                break;
            }

            var afterLock = pos + needle.Length;
            while (afterLock < text.Length && char.IsWhiteSpace(text[afterLock]))
            {
                afterLock++;
            }

            if (afterLock < text.Length && text[afterLock] == '{')
            {
                var close = MatchingBrace(text, afterLock);
                spans.Add((afterLock, close));
                from = close + 1;
            }
            else
            {
                var statementEnd = text.IndexOf(';', afterLock);
                if (statementEnd > afterLock)
                {
                    spans.Add((afterLock, statementEnd));
                    from = statementEnd + 1;
                }
                else
                {
                    from = afterLock + 1;
                }
            }
        }

        return spans;
    }

    private static int MatchingBrace(string text, int openIndex)
    {
        var depth = 0;
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inLineComment)
            {
                if (ch == '\n') inLineComment = false;
                continue;
            }

            if (inBlockComment)
            {
                if (ch == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }

            if (ch == '/' && next == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (ch == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (ch == '"')
            {
                inString = true;
                continue;
            }

            if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return i;
        }

        throw new InvalidOperationException($"Unmatched brace at {openIndex}");
    }
}
