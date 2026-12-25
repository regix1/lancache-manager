using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using static LancacheManager.Tests.DepotImportTests;

namespace LancacheManager.Tests;

/// <summary>
/// A reconnect that Steam does not answer in time goes to another server. The real SteamKit client runs here against
/// two servers of the test on the loopback address, and its list holds only these two, so no case reaches Steam.
/// The service keeps its own limit of a minute for each step. The test ends the wait for a silent server itself, so no
/// case depends on how fast the machine is.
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
        using var silent = new LocalServer("127.0.0.1", answersConnect: silentStep != "connect");
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, answersLogon: working, silent, working);
        if (silentStep == "connect") silent.Accepted = () => steam.EndWait("_connectedTcs");

        Exception? failure = await Record.ExceptionAsync(() => steam.ReconnectAsync());

        Assert.Null(failure);
        Assert.Equal(1, silent.Connections);
        Assert.Equal(working.EndPoint, steam.CurrentServer);
        Assert.DoesNotContain(fixture.Events.Snapshots, sent => sent.Event == SignalREvents.SteamSessionError);
    }

    [Fact]
    public async Task AReconnectThatIsAnswered_KeepsTheOrderOfTheServersAsync()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var first = new LocalServer("127.0.0.1");
        using var second = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, answersLogon: first, first, second);

        await steam.ReconnectAsync();
        await steam.ReconnectAsync();

        Assert.Equal(0, second.Connections);
        Assert.Equal(first.EndPoint, steam.CurrentServer);
        Assert.Equal([first.EndPoint, second.EndPoint], steam.ServerOrder);
    }

    [Fact]
    public async Task AReconnectThatIsCanceled_KeepsTheOrderOfTheServersAsync()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        using var cancel = new CancellationTokenSource();
        using var silent = new LocalServer("127.0.0.1", answersConnect: false) { Accepted = cancel.Cancel };
        using var working = new LocalServer("127.0.0.2");
        await using var steam = new LocalSteam(fixture.Service, answersLogon: working, silent, working);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => steam.ReconnectAsync(cancel.Token));

        Assert.Equal((1, 0), (silent.Connections, working.Connections));
        Assert.Equal([silent.EndPoint, working.EndPoint], steam.ServerOrder);
    }

    /// <summary>
    /// Gives the service's own client a list of local servers and runs its callbacks. A logon is answered inside the
    /// client, because the local servers do not speak Steam's encrypted messages.
    /// </summary>
    private sealed class LocalSteam : IDebugNetworkListener, IAsyncDisposable
    {
        private readonly SteamKit2Service _service;
        private readonly SteamClient _client;
        private readonly LocalServer _answersLogon;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _callbacks;

        public LocalSteam(SteamKit2Service service, LocalServer answersLogon, params LocalServer[] servers)
        {
            _service = service;
            _answersLogon = answersLogon;
            Method("InitializeSteamClient").Invoke(service, null);

            _client = Get<SteamClient>(service, "_steamClient");
            SteamConfiguration configuration = SteamConfiguration.Create(config => config
                .WithDirectoryFetch(false)
                .WithProtocolTypes(ProtocolTypes.Tcp)
                .WithConnectionTimeout(TimeSpan.FromMinutes(1))
                .WithServerListProvider(new LocalServerList(servers)));
            typeof(CMClient).GetField("<Configuration>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(_client, configuration);
            _client.DebugNetworkListener = this;

            CallbackManager manager = Get<CallbackManager>(service, "_manager");
            _callbacks = Task.Run(() =>
            {
                while (!_stop.IsCancellationRequested) manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(50));
            });
        }

        public EndPoint? CurrentServer => _client.CurrentEndPoint;
        public EndPoint[] ServerOrder => [.. _client.Servers.GetAllEndPoints().Select(server => server.EndPoint)];

        public Task ReconnectAsync(CancellationToken cancellationToken = default) =>
            (Task)Method("EnsureSessionAsync").Invoke(_service, [cancellationToken, true, null])!;

        /// <summary>Ends the service's wait for a connect or a logon as its limit does after a minute.</summary>
        public void EndWait(string wait) =>
            Get<TaskCompletionSource>(_service, wait).TrySetException(new TimeoutException("Steam did not answer"));

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] bytes)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] bytes)
        {
            if (msgType != EMsg.ClientLogon) return;

            if (!_answersLogon.EndPoint.Equals(_client.CurrentEndPoint))
            {
                EndWait("_loggedOnTcs");
                return;
            }

            var answer = new ClientMsgProtobuf<CMsgClientLogonResponse>(EMsg.ClientLogOnResponse);
            answer.Body.eresult = (int)EResult.OK;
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

    private sealed class LocalServerList(LocalServer[] servers) : IServerListProvider
    {
        public DateTime LastServerListRefresh => DateTime.UtcNow;

        public Task<IEnumerable<ServerRecord>> FetchServerListAsync() =>
            Task.FromResult<IEnumerable<ServerRecord>>([.. servers.Select(server => ServerRecord.CreateSocketServer(server.EndPoint))]);

        public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints) => Task.CompletedTask;
    }

    /// <summary>Takes connections and opens Steam's encrypted channel on them, or never says a word.</summary>
    private sealed class LocalServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly bool _answersConnect;
        private readonly ConcurrentBag<TcpClient> _open = [];
        private int _connections;

        public LocalServer(string address, bool answersConnect = true)
        {
            _answersConnect = answersConnect;
            _listener = new TcpListener(IPAddress.Parse(address), 0);
            _listener.Start();
            _ = AcceptAsync();
        }

        /// <summary>Runs after each connection the server took.</summary>
        public Action? Accepted { get; set; }
        public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;
        public int Connections => Volatile.Read(ref _connections);

        public void Dispose()
        {
            _listener.Stop();
            foreach (TcpClient connection in _open) connection.Dispose();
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
                    if (_answersConnect) _ = OpenChannelAsync(connection.GetStream());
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
