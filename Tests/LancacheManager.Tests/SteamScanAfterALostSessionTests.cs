using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Models;
using SteamKit2;
using SteamKit2.Internal;
using static LancacheManager.Tests.DepotImportTests;
using static LancacheManager.Tests.SteamAppTextsTests;

namespace LancacheManager.Tests;

/// <summary>
/// Steam can end the app's session because the account is used elsewhere. The message then says that the saved sign-in is
/// still there and that a retry is enough, so the next scan has to use that sign-in. A scan without it finishes as a
/// success and leaves out every game Steam lists for the account only.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class SteamScanAfterALostSessionTests
{
    private const uint Game = 100;

    [Theory]
    [InlineData(EResult.LogonSessionReplaced, true)]
    [InlineData(EResult.LogonSessionReplaced, false)]
    [InlineData(EResult.LoggedInElsewhere, true)]
    [InlineData(EResult.LoggedInElsewhere, false)]
    public async Task TheNextScan_UsesTheSavedSignInAsync(EResult reason, bool duringAScan)
    {
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        SteamKit2Service service = fixture.Service;
        var steam = new SteamWithTexts { ChangedApps = [Game] };
        bool endSession = duringAScan;
        steam.OnRequest = _ =>
        {
            // Steam names the depots of this game to a session with the account only.
            steam.Texts[Game] = AppText(Game, "Game X", "game", steam.Logons[^1] == EAccountType.Individual ? Lists(Depot) : "");
            if (!endSession) return;
            endSession = false;
            EndSession(service, reason);
        };

        if (duringAScan)
        {
            OperationRun lost = await ScanWithANewLogonAsync(service, steam);
            Assert.Equal("failed", lost.Status);
            Assert.Contains("Retry the operation", lost.Error);
            Assert.Equal([EAccountType.Individual], steam.Logons);
        }
        else
        {
            steam.Attach(service);
            EndSession(service, reason);
            Assert.Contains(fixture.Events.Snapshots, sent => sent.Event == SignalREvents.SteamSessionError);
        }

        OperationRun next = await ScanWithANewLogonAsync(service, steam);

        string depot = await DescribeDepotAsync(fixture, Depot);
        Assert.True(depot == $"app {Game} 'Game X', download 'Game X'",
            $"Steam ended the session once ({reason}). The card still says signed in: {service.IsSteamAuthenticated}. "
            + $"The next scan ended as {next.Status} after a logon as {steam.Logons[^1]}, and the depot of a game "
            + $"that only the account can see reads: {depot}");
    }

    private static void EndSession(SteamKit2Service service, EResult reason)
    {
        var message = new ClientMsgProtobuf<CMsgClientLoggedOff>(EMsg.ClientLoggedOff);
        message.Body.eresult = (int)reason;
        Get<SteamClient>(service, "_steamClient").GetHandler<SteamUser>()!
            .HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientLoggedOff, message.Serialize()));
        CallbackManager callbacks = Get<CallbackManager>(service, "_manager");
        while (callbacks.RunCallbacks())
        {
        }
    }

    // Every scan leaves Steam at its end, so the next one logs on again.
    private static async Task<OperationRun> ScanWithANewLogonAsync(SteamKit2Service service, SteamWithTexts steam)
    {
        SteamClient client = steam.Attach(service);
        Set(service, "_isLoggedOn", false);
        return await RunScanAsync(service, client, full: false);
    }
}
