using LancacheManager.Core.Services.SteamPrefill;
using static LancacheManager.Tests.DaemonTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// The login command of SocketDaemonClient and of TcpDaemonClient gets the daemon's prompt from the
/// credential-challenge event. Feeds a synthetic frame through the internal ProcessMessage seam (the same idiom as
/// <see cref="DaemonClientEventDrainTests"/>), so no socket connection is needed.
/// </summary>
public class DaemonClientChallengeWaiterTests
{
    private const string ChallengeFrame =
        """{"type":"credential-challenge","data":{"challengeId":"chal-waiter-1","credentialType":"username"}}""";

    [Fact]
    public Task SocketDaemonClient_LoginGetsTheDaemonsPromptAsync()
    {
        SocketDaemonClient client = NewSocketClient();
        return AssertLoginGetsThePromptAsync(client, client.ProcessMessage);
    }

    [Fact]
    public Task TcpDaemonClient_LoginGetsTheDaemonsPromptAsync()
    {
        TcpDaemonClient client = NewTcpClient();
        return AssertLoginGetsThePromptAsync(client, client.ProcessMessage);
    }

    private static async Task AssertLoginGetsThePromptAsync(IDaemonClient client, Action<string> processMessage)
    {
        // The login command installs its waiter synchronously before its first await, so the waiter is in place once
        // the call returns its task. With no daemon to reach, the command itself still tries to connect.
        Task<CredentialChallenge?> loginTask = client.StartLoginAsync(TimeSpan.FromSeconds(5));

        processMessage(ChallengeFrame);

        CredentialChallenge? login = await loginTask;
        Assert.NotNull(login);
        Assert.Equal("chal-waiter-1", login.ChallengeId);

        client.Dispose();
    }
}
