using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using static LancacheManager.Tests.DepotImportTests;
using static LancacheManager.Tests.SteamAppTextsTests;

namespace LancacheManager.Tests;

/// <summary>
/// A reconnect that Steam does not answer in time goes to another server. The real SteamKit client runs here against
/// two servers of the test on the loopback address, and its list holds only these two, so no case reaches Steam.
/// The service keeps its own limit of a minute for each step. The test ends the wait for a silent server itself, so no
/// case but the one about the limit depends on how fast the machine is. The scans below run on the scripted Steam of
/// the text tests and meet empty answers and lost connections; the last case looks at the status event after a reset.
/// </summary>
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class SteamSilentServerTests
{
    [Theory]
    [InlineData("connect")]
    [InlineData("logon")]
    public async Task AReconnectToASilentServer_GoesOnWithTheOtherOneAsync(string silentStep)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var silent = new LocalServer("127.0.0.1", answersConnect: silentStep != "connect") { Logon = null };
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, silent, working);
        if (silentStep == "connect") silent.Accepted = () => steam.EndWait("_connectedTcs");

        Exception? failure = await Record.ExceptionAsync(() => steam.ReconnectAsync());

        Assert.Null(failure);
        Assert.Equal(1, silent.Connections);
        Assert.Equal(working.EndPoint, steam.CurrentServer);
        Assert.DoesNotContain(fixture.Events.Snapshots, sent => sent.Event == SignalREvents.SteamSessionError);
    }

    // Both tries of a connect share one limit. It is short here, and nothing but the service ends the wait.
    [Fact]
    public async Task AFirstConnectToASilentServer_ReachesTheOtherOneInsideTheLimitAsync()
    {
        TimeSpan limit = TimeSpan.FromSeconds(12);
        await using Fixture fixture = await Fixture.CreateAsync();
        Set(fixture.Service, "_sessionStepLimit", limit);
        using var silent = new LocalServer("127.0.0.1", answersConnect: false);
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, silent, working);

        Stopwatch watch = Stopwatch.StartNew();
        Exception? failure = await Record.ExceptionAsync(() => steam.EnsureSessionAsync());
        TimeSpan elapsed = watch.Elapsed;

        Assert.Null(failure);
        Assert.InRange(elapsed, limit / 2, limit);
        Assert.Equal((1, 1), (silent.Connections, working.Connections));
        Assert.Equal(working.EndPoint, steam.CurrentServer);
        Assert.Equal([working.EndPoint, silent.EndPoint], steam.ServerOrder);
    }

    // SteamKit asks Steam's web address for its server list first, and a second connect or a disconnect blocks until that
    // answered. The limit and a sign-out have to end the wait all the same.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerListThatNeverComes_DoesNotOutlastTheWaitAsync(bool signOut)
    {
        TimeSpan limit = TimeSpan.FromSeconds(10);
        await using Fixture fixture = await Fixture.CreateAsync();
        Set(fixture.Service, "_sessionStepLimit", limit);
        using var server = new LocalServer("127.0.0.1");
        await using var steam = new LocalSteam(fixture.Service, server);
        var list = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        steam.ServerList.Ready = list.Task;
        try
        {
            // On another thread, because a connect that blocks would hold this one.
            Task session = Task.Run(() => steam.EnsureSessionAsync());
            // Past the pause that follows the first half of the limit.
            if (signOut) await Task.Delay(limit / 2 + TimeSpan.FromSeconds(2.5));
            Task end = signOut ? fixture.Service.LogoutAsync() : Task.CompletedTask;

            Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => session.WaitAsync(limit * 2));

            if (signOut) Assert.IsAssignableFrom<OperationCanceledException>(failure);
            else Assert.IsType<ServiceUnavailableException>(failure);
            await end.WaitAsync(limit);
        }
        finally
        {
            list.SetResult();
        }
    }

    // A request that carries a code is never made again, so only the connect itself can go to the other server.
    [Fact]
    public async Task ASignInWithATypedCode_LeavesASilentServerForTheOtherOneAsync()
    {
        using RSA rsa = RSA.Create(2048);
        using var fixture = new SteamSessionPolicyTests.Fixture();
        using var silent = new LocalServer("127.0.0.1", answersConnect: false);
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, silent, working);
        silent.Accepted = () => steam.EndWait("_connectedTcs");
        steam.SignIn = new SteamSignInRefusalTests.SteamAuthListener(steam.Client, rsa.ExportParameters(false),
            EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceCode, EResult.OK, EResult.OK);
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(caller);
        Set(fixture.Service, "_hasPendingLoginOwner", true);
        Set(fixture.Service, "_pendingLoginUsername", "steam-user");

        SteamKit2Service.AuthenticationResult result = await fixture.Service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "12345", caller: caller, attemptId: login.AttemptId)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.Success, result.StageKey);
        Assert.Equal((1, 1), (silent.Connections, working.Connections));
        Assert.Equal(working.EndPoint, steam.CurrentServer);
    }

    // A check asks for the session while the sign-in waits for the phone. Steam never answers a logon without an account
    // here, so the approved sign-in would run out of time if the check came before it.
    [Fact]
    public async Task AnApprovedSignIn_GoesBeforeACheckThatWaitsAsync()
    {
        using RSA rsa = RSA.Create(2048);
        using var fixture = new SteamSessionPolicyTests.Fixture();
        using var server = new LocalServer("127.0.0.1");
        await using var steam = new LocalSteam(fixture.Service, server) { AnswersAnonymousLogon = false };
        steam.SignIn = new SteamSignInRefusalTests.SteamAuthListener(steam.Client, rsa.ExportParameters(false),
            EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation, EResult.OK);
        Task? check = null;
        server.Accepted = () => check ??= steam.EnsureSessionAsync();
        var caller = new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true);
        IntegrationLogin login = await fixture.Storage.BeginIntegrationLoginAsync(caller);
        fixture.Storage.SetIntegrationLoginExpiry(login, DateTime.UtcNow.AddSeconds(15));
        Set(fixture.Service, "_pendingLoginUsername", "steam-user");

        SteamKit2Service.AuthenticationResult result = await fixture.Service.AuthenticateAsync(
            "steam-user", "password", allowMobileConfirmation: true, caller: caller, attemptId: login.AttemptId)
            .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(result.Success, $"{result.StageKey}, logons: {string.Join(", ", steam.Logons)}");
        await check!.WaitAsync(TimeSpan.FromSeconds(10));
        // The check goes on in the session of the sign-in.
        Assert.Equal([EAccountType.Individual], steam.Logons);
        Assert.Equal(EAccountType.Individual, steam.Client.SteamID?.AccountType);
        Assert.Equal(1, server.Connections);
        Assert.Equal(1, Get<SemaphoreSlim>(fixture.Service, "_sessionGate").CurrentCount);
    }

    [Fact]
    public async Task AReconnect_GoesToAnotherServerAsync()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var first = new LocalServer("127.0.0.1");
        using var second = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, first, second);

        await steam.ReconnectAsync();
        await steam.ReconnectAsync();

        Assert.Equal((1, 1), (first.Connections, second.Connections));
        Assert.Equal(second.EndPoint, steam.CurrentServer);
        Assert.Equal([second.EndPoint, first.EndPoint], steam.ServerOrder);
    }

    // The answer comes from inside the client here, so SteamKit does not mark the server as bad by itself.
    [Fact]
    public async Task ABusyServer_IsLeftForTheOtherOneAsync()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var busy = new LocalServer("127.0.0.1") { Logon = EResult.TryAnotherCM };
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, busy, working);

        Exception? failure = await Record.ExceptionAsync(() => steam.EnsureSessionAsync());

        Assert.Null(failure);
        Assert.Equal((1, 1), (busy.Connections, working.Connections));
        Assert.Equal(working.EndPoint, steam.CurrentServer);
    }

    [Fact]
    public async Task AChangeToASignedInSession_KeepsTheOrderOfTheServersAsync()
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        using var first = new LocalServer("127.0.0.1");
        using var second = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, first, second);

        Set(fixture.Service, "_hasPendingLoginOwner", true);
        await steam.EnsureSessionAsync();
        Assert.Equal(EAccountType.AnonUser, steam.Client.SteamID?.AccountType);
        Set(fixture.Service, "_hasPendingLoginOwner", false);
        await steam.EnsureSessionAsync();

        Assert.Equal(EAccountType.Individual, steam.Client.SteamID?.AccountType);
        Assert.Equal((2, 0), (first.Connections, second.Connections));
        Assert.Equal([first.EndPoint, second.EndPoint], steam.ServerOrder);
    }

    // The service waits up to a minute for the server, and a second check waits behind the first one.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ASignOutDuringAnUnansweredConnect_EndsAtOnceAsync(int checks)
    {
        TimeSpan atOnce = TimeSpan.FromSeconds(10);
        using RSA rsa = RSA.Create(2048);
        await using Fixture fixture = await CreateFixtureAsync(signedIn: true);
        fixture.State.UpdateState(state => state.LastViabilityCheck = null);
        using var server = new LocalServer("127.0.0.1", answersConnect: false);
        await using var steam = new LocalSteam(fixture.Service, server);
        using var asked = new SemaphoreSlim(0);
        fixture.CheckChanges = async (_, cancellationToken) =>
        {
            var number = (Task<uint>)Invoke(fixture.Service, "GetPicsChangeNumberAsync", cancellationToken)!;
            asked.Release();
            return (await number, false);
        };

        var running = new List<Task<IncrementalViabilityCheck>>();
        for (int check = 0; check < checks; check++)
        {
            running.Add(fixture.Service.CheckViabilityAsync(CancellationToken.None));
            Assert.True(await asked.WaitAsync(atOnce));
        }
        await fixture.Service.LogoutAsync().WaitAsync(atOnce);

        foreach (Task<IncrementalViabilityCheck> check in running)
            Assert.Equal("errors.steam.connectionFailed", (await check.WaitAsync(atOnce)).StageKey);
        Assert.Null(Get<SteamAuthStorageService>(fixture.State, "_steamAuthStorage").GetAuthData().RefreshToken);

        server.AnswersConnect = true;
        steam.SignIn = new SteamSignInRefusalTests.SteamAuthListener(steam.Client, rsa.ExportParameters(false),
            EResult.OK, EAuthSessionGuardType.k_EAuthSessionGuardType_EmailCode, EResult.OK, EResult.OK);
        SteamKit2Service.AuthenticationResult signIn = await fixture.Service
            .AuthenticateAsync("steam-user", "password", caller: new IntegrationCaller(null, null, false))
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(signIn.RequiresEmailCode, signIn.StageKey);
    }

    [Fact]
    public async Task AReconnectThatIsCanceled_KeepsTheOrderOfTheServersAsync()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var cancel = new CancellationTokenSource();
        using var silent = new LocalServer("127.0.0.1", answersConnect: false) { Accepted = cancel.Cancel };
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, silent, working);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => steam.ReconnectAsync(cancel.Token));

        Assert.Equal((1, 0), (silent.Connections, working.Connections));
        Assert.Equal([silent.EndPoint, working.EndPoint], steam.ServerOrder);
    }

    // Steam answers the question for its newest change number with 0 as often as named.
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task AChangeNumberOfZero_IsAskedForAgainUpToTheLimitAsync(bool full, int zeros)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        fixture.Source = """{"applist":{"apps":[{"appid":400,"name":"L"}]}}""";
        int questions = 0;
        var steam = new SteamWithTexts
        {
            ChangedApps = [400],
            OnChanges = answer =>
            {
                if (answer.since_change_number == 0 && ++questions <= zeros) answer.current_change_number = 0;
            }
        };

        OperationRun run = await ScanAsync(fixture, steam, full);

        bool fails = zeros == 3;
        Assert.Equal(3, questions);
        Assert.Equal(fails ? "failed" : "completed", run.Status);
        Assert.Equal(fails ? "errors.steam.connectionFailed" : null, run.FailureReason?.StageKey);
        uint saved = fails ? 100u : 101u;
        Assert.Equal(saved, fixture.State.GetState().LastPicsChangeNumber);
        Assert.Equal(saved, (await fixture.Pics.LoadFromJsonAsync())!.Metadata!.LastChangeNumber);
    }

    [Fact]
    public async Task AnEmptyListOfChanges_IsAskedForAgainBeforeTheScanGoesOnAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var asked = new List<uint>();
        var steam = new SteamWithTexts
        {
            ChangedApps = [100],
            ChangeNumber = 1500,
            OnChanges = answer =>
            {
                if (answer.since_change_number == 0) return;
                asked.Add(answer.since_change_number);
                // Only the second question from the saved number names the changed game.
                if (asked.Count != 2) answer.app_changes.Clear();
            }
        };
        steam.Texts[100] = AppText(100, "Game X", "game", Lists(Depot));

        AssertCompleted(await ScanAsync(fixture, steam));

        Assert.Equal([100u, 100u], asked.Take(2));
        Assert.Equal("app 100 'Game X', download 'Game X'", await DescribeDepotAsync(fixture));
        Assert.Equal(1500u, fixture.State.GetState().LastPicsChangeNumber);
    }

    // A scan takes no more changes once it holds 500,000 apps.
    [Fact]
    public async Task AScanThatStopsBeforeTheNewestChange_KeepsTheLastNumberItReadAsync()
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts
        {
            ChangeNumber = 9000,
            OnChanges = answer =>
            {
                if (answer.since_change_number == 0) return;
                answer.since_change_number = 150;
                answer.app_changes.AddRange(Enumerable.Range(1, 500_000)
                    .Select(appId => new CMsgClientPICSChangesSinceResponse.AppChange { appid = (uint)appId, change_number = 150 }));
            }
        };
        steam.Attach(fixture.Service);
        Set(fixture.Service, "_lastChangeNumberSeen", 100u);

        List<uint> apps = await (Task<List<uint>>)Invoke(fixture.Service, "GetAppIdsViaPicsAsync", CancellationToken.None, true)!;

        Assert.Equal(500_000, apps.Count);
        Assert.Equal(150u, Get<uint>(fixture.Service, "_lastChangeNumberSeen"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnectionLostBeforeTheLookupOfUnknownDepots_IsMadeAgainAsync(bool steamAnswers)
    {
        await using Fixture fixture = await CreateFixtureAsync();
        var steam = new SteamWithTexts { ChangedApps = [400] };
        steam.Texts[Depot - 1] = AppText(Depot - 1, "Game O", "game", Lists(Depot));
        if (!steamAnswers) steam.FailLogon = _ => TimedOut("logon");
        fixture.Events.BeforeSend = (name, content) =>
        {
            if (IsScanStage(name, content, "signalr.depotMapping.resolvingOrphans")) Set(fixture.Service, "_isLoggedOn", false);
        };

        OperationRun run = await ScanAsync(fixture, steam);

        AssertCompleted(run, unreadApps: steamAnswers ? 0 : 1);
        Assert.Equal(
            steamAnswers ? $"app {Depot - 1} 'Game O', download 'Game O'" : "no app, download ''",
            await DescribeDepotAsync(fixture));
        Assert.Single(steam.LogonsAfterApps);
    }

    // The first write of a reset clears the saved login; a folder in place of its unfinished file refuses it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLastStatusEventOfAReset_FindsTheSignInFreeAsync(bool writeFails)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, SignInAccessAtStatusEvent>();
        var events = (SignInAccessAtStatusEvent)(object)notifications;
        events.Access = () => fixture.Storage.GetIntegrationAccess(new IntegrationCaller(fixture.Owner, Guid.NewGuid(), true));
        CacheScanGateHarness.SetField(fixture.Service, "_notifications", notifications);
        if (writeFails) Directory.CreateDirectory(fixture.Storage.GetCredentialsFilePath() + ".tmp");

        Exception? failure = await Record.ExceptionAsync(() => fixture.Service.ClearAllSteamAuthAsync());

        Assert.Equal(writeFails, failure is not null);
        Assert.NotEmpty(events.Reasons);
        Assert.NotEqual("release-in-progress", events.Reasons[^1]);
    }

    /// <summary>Keeps why a sign-in would be refused at each Steam status event, or null when none would be.</summary>
    private class SignInAccessAtStatusEvent : NullReturningProxy
    {
        public Func<IntegrationAccess> Access { get; set; } = null!;
        public List<string?> Reasons { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (args is [SignalREvents.SteamAuthStatusChanged, ..]) Reasons.Add(Access().OwnershipReason);
            return base.Invoke(targetMethod, args);
        }
    }

    /// <summary>
    /// Gives the service's own client a list of local servers and runs its callbacks. A logon is answered inside the
    /// client, because the local servers do not speak Steam's encrypted messages.
    /// </summary>
    internal sealed class LocalSteam : IDebugNetworkListener, IAsyncDisposable
    {
        private readonly SteamKit2Service _service;
        private readonly SteamClient _client;
        private readonly LocalServer[] _servers;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _callbacks;

        public LocalSteam(SteamKit2Service service, params LocalServer[] servers)
        {
            _service = service;
            _servers = servers;
            ServerList = new LocalServerList(servers);
            Method("InitializeSteamClient").Invoke(service, null);
            Set(service, "_isLoggedOn", false);

            _client = Get<SteamClient>(service, "_steamClient");
            SteamConfiguration configuration = SteamConfiguration.Create(config => config
                .WithDirectoryFetch(false)
                .WithProtocolTypes(ProtocolTypes.Tcp)
                .WithConnectionTimeout(TimeSpan.FromMinutes(1))
                .WithServerListProvider(ServerList));
            typeof(CMClient).GetField("<Configuration>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_client, configuration);
            _client.DebugNetworkListener = this;

            CallbackManager manager = Get<CallbackManager>(service, "_manager");
            _callbacks = Task.Run(() =>
            {
                while (!_stop.IsCancellationRequested) manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(50));
            });
        }

        public SteamClient Client => _client;
        public LocalServerList ServerList { get; }
        public EndPoint? CurrentServer => _client.CurrentEndPoint;
        public EndPoint[] ServerOrder => [.. _client.Servers.GetAllEndPoints().Select(server => server.EndPoint)];

        /// <summary>Answers the messages of a sign-in; without it they stay unanswered.</summary>
        public IDebugNetworkListener? SignIn { get; set; }

        /// <summary>False leaves a logon without an account waiting for its answer.</summary>
        public bool AnswersAnonymousLogon { get; init; } = true;

        /// <summary>The kind of account of each logon, in order.</summary>
        public ConcurrentQueue<EAccountType> Logons { get; } = new();

        public Task ReconnectAsync(CancellationToken cancellationToken = default) => EnsureSessionAsync(true, cancellationToken);

        public Task EnsureSessionAsync(bool forceReconnect = false, CancellationToken cancellationToken = default) =>
            (Task)Method("EnsureSessionAsync").Invoke(_service, [cancellationToken, forceReconnect, null])!;

        /// <summary>Ends the service's wait for a connect or a logon as its limit does after a minute.</summary>
        public void EndWait(string wait) =>
            Get<TaskCompletionSource>(_service, wait).TrySetException(new TimeoutException("Steam did not answer"));

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
        {
            SignIn?.OnOutgoingNetworkMessage(msgType, bytes);
            if (msgType != EMsg.ClientLogon) return;

            var logon = new ClientMsgProtobuf<CMsgClientLogon>(new PacketClientMsgProtobuf(msgType, bytes));
            var account = new SteamID(logon.ProtoHeader.steamid);
            Logons.Enqueue(account.AccountType);
            if (account.AccountType == EAccountType.AnonUser && !AnswersAnonymousLogon) return;

            if (_servers.Single(server => server.EndPoint.Equals(_client.CurrentEndPoint)).Logon is not { } result)
            {
                EndWait("_loggedOnTcs");
                return;
            }

            if (result == EResult.OK)
            {
                // The client notes the account of a logon by itself only for an answer that came over its connection.
                typeof(CMClient).GetProperty(nameof(CMClient.SteamID))!.SetValue(_client, account);
            }

            var answer = new ClientMsgProtobuf<CMsgClientLogonResponse>(EMsg.ClientLogOnResponse);
            answer.Body.eresult = (int)result;
            _client.GetHandler<SteamUser>()!.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientLogOnResponse, answer.Serialize()));
        }

        public async ValueTask DisposeAsync()
        {
            _client.Disconnect();
            _stop.Cancel();
            await _callbacks;
            _stop.Dispose();
        }

        private static MethodInfo Method(string name) =>
            typeof(SteamKit2Service).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    }

    internal sealed class LocalServerList(LocalServer[] servers) : IServerListProvider
    {
        public DateTime LastServerListRefresh => DateTime.UtcNow;

        /// <summary>The list is handed out once this ends.</summary>
        public Task Ready { get; set; } = Task.CompletedTask;

        public async Task<IEnumerable<ServerRecord>> FetchServerListAsync()
        {
            await Ready;
            return [.. servers.Select(server => ServerRecord.CreateSocketServer(server.EndPoint))];
        }

        public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints) => Task.CompletedTask;
    }

    /// <summary>Takes connections and opens Steam's encrypted channel on them, or never says a word.</summary>
    internal sealed class LocalServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly ConcurrentBag<TcpClient> _open = [];
        private int _connections;

        public LocalServer(string address, bool answersConnect = true)
        {
            AnswersConnect = answersConnect;
            _listener = new TcpListener(IPAddress.Parse(address), 0);
            _listener.Start();
            _ = AcceptAsync();
        }

        public bool AnswersConnect { get; set; }

        /// <summary>What a logon on this server is answered with; null when the server never answers it.</summary>
        public EResult? Logon { get; init; } = EResult.OK;

        /// <summary>Runs after each connection the server took.</summary>
        public Action? Accepted { get; set; }
        public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;
        public int Connections => Volatile.Read(ref _connections);

        public void HangUp()
        {
            foreach (TcpClient connection in _open) connection.Dispose();
        }

        public void Dispose()
        {
            _listener.Stop();
            HangUp();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient connection = await _listener.AcceptTcpClientAsync();
                    _open.Add(connection);
                    Interlocked.Increment(ref _connections);
                    if (AnswersConnect) _ = OpenChannelAsync(connection.GetStream());
                    Accepted?.Invoke();
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private static async Task OpenChannelAsync(NetworkStream stream)
        {
            try
            {
                // Protocol version 1, the public universe, and 16 bytes of challenge.
                byte[] request = new byte[24];
                BinaryPrimitives.WriteUInt32LittleEndian(request, 1);
                BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4), (uint)EUniverse.Public);

                // SteamKit starts to read before it has noted its own connect, and drops a request that comes in between.
                // A server this close is often that fast on a busy machine, so it asks until the client answers.
                byte[] header = new byte[8];
                Task answer = stream.ReadExactlyAsync(header).AsTask();
                do
                {
                    await SendAsync(stream, EMsg.ChannelEncryptRequest, request);
                }
                while (await Task.WhenAny(answer, Task.Delay(100)) != answer);
                await answer;
                await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)]);

                byte[] result = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)EResult.OK);
                await SendAsync(stream, EMsg.ChannelEncryptResult, result);
                await stream.CopyToAsync(Stream.Null);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The client left.
            }
        }

        /// <summary>One message as Steam frames it: length, "VT01", then type, both job numbers and the body.</summary>
        private static async Task SendAsync(NetworkStream stream, EMsg type, byte[] body)
        {
            byte[] packet = new byte[8 + 20 + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)(20 + body.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 0x31305456);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), (uint)type);
            packet.AsSpan(12, 16).Fill(0xFF);
            body.CopyTo(packet, 28);
            await stream.WriteAsync(packet);
        }
    }
}
