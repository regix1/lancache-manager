using LancacheManager.Core.Services.SteamPrefill;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

/// <summary>
/// A sign-in whose login command cannot reach the daemon, because the daemon refuses the connection or drops it once
/// the command is sent, has failed. Both ways of starting a sign-in must answer that failure, so the page shows that
/// the sign-in step failed, instead of waiting out the challenge wait and answering no challenge, which leaves a
/// spinner with no error or lets a signed-in session read as confirmed.
/// </summary>
public sealed class DaemonLoginStartFailureTests
{
    // A refused connect is retried for 30 s before it fails (TcpDaemonClient), so that case waits longer for its challenge.
    private static readonly TimeSpan RefusedChallengeWait = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DroppedChallengeWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(75);

    [Fact]
    public async Task EveryLoginStart_ADaemonThatRefusesOrDropsTheCommand_AnswersTheFailureAsync()
    {
        var broken = new List<string>();
        foreach (var withDispatch in new[] { false, true })
        {
            foreach (var dropAfterSend in new[] { false, true })
            {
                ScriptedDaemon? daemon = null;
                daemon = new ScriptedDaemon(type =>
                {
                    // The daemon goes away once the login command reaches it, before any challenge.
                    if (type == "login")
                        daemon!.Drop();
                    return new Reply(true);
                });
                using var owned = daemon;
                if (!dropAfterSend)
                    daemon.Drop();

                var challengeWait = dropAfterSend ? DroppedChallengeWait : RefusedChallengeWait;
                CredentialChallenge? challenge = null;
                Exception? failure = null;
                try
                {
                    challenge = await (withDispatch
                        ? daemon.Client.StartLoginWithDispatchAsync(challengeWait, () => { })
                        : daemon.Client.StartLoginAsync(challengeWait)).WaitAsync(Bound);
                }
                catch (Exception ex) when (ex is not TimeoutException)
                {
                    failure = ex;
                }

                if (failure is null or OperationCanceledException)
                {
                    var start = withDispatch ? "a sign-in started with a dispatch callback" : "a sign-in started without a dispatch callback";
                    var how = dropAfterSend ? "dropped the connection after the login command" : "refused the connection";
                    broken.Add($"{start}: the daemon {how}, yet the start answered "
                        + (failure is null ? $"{(challenge is null ? "no challenge" : "a challenge")} and no failure" : "a cancel")
                        + " after the challenge wait");
                }
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }
}
