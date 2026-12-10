using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

public sealed partial class PrefillContainerOrchestrationTests
{
    // A running persistent container that a Start re-adopts is read once for its live status. When the daemon reports a
    // sign-in while that read is on its way, the signed-out answer the read carries is older than the sign-in, so
    // the container stays signed in, in every order of the read's answer and the daemon's report.
    [Fact]
    public async Task AReadoptedContainerThatSignsInDuringItsStatusReadStaysSignedInInEveryOrderAsync()
    {
        var failures = new List<string>();
        foreach (var signInDuringRead in new[] { true, false })
        {
            var (_, database) = NewDatabase();
            var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
            var sessionId = await SeedActivePersistentRowAsync(sessionService, DateTime.UtcNow.AddDays(30));
            // The startup list does not answer, so the next Start adopts the running container.
            var gateway = new RecordingContainerGateway { HoldListContainers = true };
            gateway.AddContainer(RunningPersistentContainer(sessionId));
            var instance = Guid.NewGuid().ToString();
            var signedIn = IdleStatus(instance);
            var signedOut = IdleStatus(instance);
            signedOut.Status = "awaiting-login";
            var current = signedOut;
            var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            var client = new FakeReconnectDaemonClient
            {
                StatusHandler = async _ =>
                {
                    if (Interlocked.Increment(ref reads) != 1) return current;
                    // The first read is answered as the daemon stood when it was asked.
                    var answer = current;
                    readEntered.TrySetResult();
                    await readRelease.Task;
                    return answer;
                },
                SelectionHandler = (_, _) => Task.CompletedTask
            };
            using var daemon = new TestSteamDaemon(
                MakeDeps(database, sessionService, Config(PersistenceMode.KeepAcrossRestart, steamEnabled: true)), gateway, () => client);

            await daemon.StartAsync(CancellationToken.None).WaitAsync(RequestAnswerBound);
            gateway.HoldListContainers = false;
            var start = daemon.StartPersistentSessionAsync(PrefillPlatform.Steam, ScheduledPrefillConstants.DeriveSystemUserId());
            await readEntered.Task.WaitAsync(RequestAnswerBound);
            if (signInDuringRead)
            {
                current = signedIn;
                await client.RaiseStatusAsync(signedIn);
            }
            readRelease.SetResult();
            await start.WaitAsync(RequestAnswerBound);
            if (!signInDuringRead)
            {
                current = signedIn;
                await client.RaiseStatusAsync(signedIn);
            }

            var session = daemon.GetActivePersistentSession();
            Assert.NotNull(session);
            Assert.Equal(sessionId, session.Id);
            if (session.AuthState != DaemonAuthState.Authenticated)
                failures.Add($"daemon signed in {(signInDuringRead ? "while the re-adopt status read was on its way" : "after the re-adopt")}: "
                    + $"the signed-in container reads {session.AuthState} (signed out: {session.SignedOut})");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
