using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Two changes wait for another server before they store anything: the Steam Web API key waits for Steam, and the import
/// of an older history waits for the database it reads from. When the session that asked for the change ends during that
/// wait, nothing is stored.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ChangeAfterASlowAnswerTests
{
    // Ends a test whose request is never answered. Nothing here takes near that long.
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASteamKeyIsStoredOnlyForALiveSessionAsync(bool sessionEnds)
    {
        const string key = "0123456789ABCDEF0123456789ABCDEF";
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Every other request of the app is answered here as well, so none leaves this test.
        using var servers = new StubHttpMessageHandler(async (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("IStoreService/GetAppList/v1", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            asked.TrySetResult();
            await answered.Task;
            return StubHttpMessageHandler.JsonResponse("""{"response":{"apps":[]}}""");
        });
        using var host = new EndpointAuthorizationHost(
            testServices: services => services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClients(servers)));
        using HttpClient visitor = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(visitor);

        Task<HttpResponseMessage> saving = visitor.PostAsJsonAsync("/api/steam-api-keys", new SaveApiKeyRequest { ApiKey = key });
        await asked.Task.WaitAsync(_limit);
        if (sessionEnds)
            await LateRequestBodyTests.RevokeAsync(host, session);
        answered.SetResult();
        using HttpResponseMessage answer = await saving.WaitAsync(_limit);

        bool stored = host.Application.Services.GetRequiredService<SteamAuthStorageService>().GetAuthData().SteamApiKey == key;
        Assert.True(sessionEnds ? !stored && !answer.IsSuccessStatusCode : stored && answer.StatusCode == HttpStatusCode.Created,
            $"{(sessionEnds ? "the session ended while Steam checked the key" : "live session")}: the save is answered "
            + $"{(int)answer.StatusCode}, and the key is {(stored ? "stored" : "not stored")}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHistoryIsImportedOnlyForALiveSessionAsync(bool sessionEnds)
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient visitor = await host.CreateAdminClientAsync();
        Guid session = await AccountHolderRouteAccessTests.SessionIdAsync(visitor);
        await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
        string client = $"late-{Guid.NewGuid():N}";
        DateTime start = DateTime.UtcNow.AddDays(-2);
        string target = context.Database.GetConnectionString()!;
        // This host names its database to the import only when it was started with one.
        host.Application.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:DefaultConnection"] = target;
        string source = await HistoryImportSource.CreateSourceAsync(target, [(client, start, start.AddMinutes(1))]);
        // The database of the import listens on a port of its own. It takes the connection and says nothing until the
        // relay to the database of this test run starts.
        var server = new NpgsqlConnectionStringBuilder(source);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var slow = new NpgsqlConnectionStringBuilder(source) { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        using var stop = new CancellationTokenSource();
        Task relay = Task.CompletedTask;
        try
        {
            Task<HttpResponseMessage> importing = visitor.PostAsJsonAsync(
                "/api/migration/import-lancache-manager",
                new DataMigrationImportRequest { ConnectionString = slow.ConnectionString },
                stop.Token);
            Assert.True(
                await Task.Run(() => listener.Server.Poll(TimeSpan.FromSeconds(30), SelectMode.SelectRead), stop.Token),
                "the import never tried its database");
            if (sessionEnds)
                await LateRequestBodyTests.RevokeAsync(host, session);
            relay = SavedDatabaseFormStartTests.RelayAsync(listener, server.Host!, server.Port, stop.Token);
            // The request already takes the token; WaitAsync adds the test's time limit.
            using HttpResponseMessage answer = await importing.WaitAsync(_limit, stop.Token);

            int stored = await context.Downloads.Where(download => download.ClientIp == client).ExecuteDeleteAsync(stop.Token);
            Assert.True(sessionEnds ? stored == 0 : stored == 1 && answer.StatusCode == HttpStatusCode.OK,
                $"{(sessionEnds ? "the session ended while the import opened its database" : "live session")}: the import is answered "
                + $"{(int)answer.StatusCode}, and {stored} of 1 downloads are stored");
        }
        finally
        {
            await stop.CancelAsync();
            await relay;
            await HistoryImportSource.DropSourceAsync(source);
        }
    }
}
