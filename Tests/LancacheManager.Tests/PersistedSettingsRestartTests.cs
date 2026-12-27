using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Settings accepted by the metrics interval, Epic refresh interval, and cache delete mode routes
/// must survive a restart and come back with the saved value instead of the default.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PersistedSettingsRestartTests
{
    [Theory]
    [InlineData("metrics-interval")]
    [InlineData("epic-interval")]
    [InlineData("cache-delete-mode")]
    public async Task SavedSettingSurvivesRestartAsync(string setting)
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using AppDbContext context = new(fixture.ScratchOptions());
        string connection = context.Database.GetConnectionString()!;
        string root = Path.Combine(Path.GetTempPath(), $"persisted-settings-restart-{Guid.NewGuid():N}");
        var firstStops = new GameLoginOfADeletedAccountTests.StopsOfTheApp();
        try
        {
            await context.Database.MigrateAsync();
            switch (setting)
            {
                case "metrics-interval":
                    await AssertMetricsIntervalPersistsAsync(root, connection, firstStops);
                    break;
                case "epic-interval":
                    await AssertEpicRefreshIntervalPersistsAsync(root, connection, firstStops);
                    break;
                case "cache-delete-mode":
                    await AssertCacheDeleteModePersistsAsync(root, connection, firstStops);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(setting), setting, null);
            }
        }
        finally
        {
            firstStops.WaitForBoth();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            await HistoryImportSource.DropSourceAsync(connection);
        }
    }

    private static async Task AssertMetricsIntervalPersistsAsync(
        string root, string connection, GameLoginOfADeletedAccountTests.StopsOfTheApp firstStops)
    {
        using (EndpointAuthorizationHost firstHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: true, testServices: services => services.AddHostedService(_ => firstStops)))
        {
            using HttpClient admin = await firstHost.CreateAdminClientAsync();
            using HttpResponseMessage saveResponse = await admin.PostAsJsonAsync("/api/metrics/interval", new { interval = 30 });
            string saveBody = await saveResponse.Content.ReadAsStringAsync();
            Assert.True(saveResponse.StatusCode == HttpStatusCode.OK, $"POST /api/metrics/interval answered {(int)saveResponse.StatusCode}: {saveBody}");
            using JsonDocument saved = JsonDocument.Parse(saveBody);
            Assert.Equal(30, saved.RootElement.GetProperty("interval").GetInt32());
        }

        using (EndpointAuthorizationHost restartedHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: false))
        {
            using HttpClient admin = await restartedHost.CreateAdminClientAsync();
            using HttpResponseMessage readResponse = await admin.GetAsync("/api/metrics/interval");
            string readBody = await readResponse.Content.ReadAsStringAsync();
            Assert.True(readResponse.StatusCode == HttpStatusCode.OK, $"GET /api/metrics/interval answered {(int)readResponse.StatusCode}: {readBody}");
            using JsonDocument loaded = JsonDocument.Parse(readBody);
            Assert.Equal(30, loaded.RootElement.GetProperty("interval").GetInt32());
        }
    }

    private static async Task AssertEpicRefreshIntervalPersistsAsync(
        string root, string connection, GameLoginOfADeletedAccountTests.StopsOfTheApp firstStops)
    {
        using (EndpointAuthorizationHost firstHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: true, testServices: services => services.AddHostedService(_ => firstStops)))
        {
            using HttpClient admin = await firstHost.CreateAdminClientAsync();
            using HttpResponseMessage saveResponse = await admin.PutAsJsonAsync("/api/epic/game-mappings/schedule/interval", 6);
            string saveBody = await saveResponse.Content.ReadAsStringAsync();
            Assert.True(saveResponse.StatusCode == HttpStatusCode.OK, $"PUT /api/epic/game-mappings/schedule/interval answered {(int)saveResponse.StatusCode}: {saveBody}");
            using JsonDocument saved = JsonDocument.Parse(saveBody);
            Assert.Equal(6d, saved.RootElement.GetProperty("intervalHours").GetDouble());
        }

        using (EndpointAuthorizationHost restartedHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: false))
        {
            using HttpClient admin = await restartedHost.CreateAdminClientAsync();
            using HttpResponseMessage readResponse = await admin.GetAsync("/api/epic/game-mappings/schedule");
            string readBody = await readResponse.Content.ReadAsStringAsync();
            Assert.True(readResponse.StatusCode == HttpStatusCode.OK, $"GET /api/epic/game-mappings/schedule answered {(int)readResponse.StatusCode}: {readBody}");
            using JsonDocument loaded = JsonDocument.Parse(readBody);
            Assert.Equal(6d, loaded.RootElement.GetProperty("refreshIntervalHours").GetDouble());
        }
    }

    private static async Task AssertCacheDeleteModePersistsAsync(
        string root, string connection, GameLoginOfADeletedAccountTests.StopsOfTheApp firstStops)
    {
        using (EndpointAuthorizationHost firstHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: true, testServices: services => services.AddHostedService(_ => firstStops)))
        {
            using HttpClient admin = await firstHost.CreateAdminClientAsync();
            using HttpResponseMessage saveResponse = await admin.PatchAsJsonAsync("/api/system/cache-delete-mode", new { deleteMode = "full" });
            string saveBody = await saveResponse.Content.ReadAsStringAsync();
            Assert.True(saveResponse.StatusCode == HttpStatusCode.OK, $"PATCH /api/system/cache-delete-mode answered {(int)saveResponse.StatusCode}: {saveBody}");
            using JsonDocument saved = JsonDocument.Parse(saveBody);
            Assert.Equal("full", saved.RootElement.GetProperty("deleteMode").GetString());
        }

        using (EndpointAuthorizationHost restartedHost = new(authenticationEnabled: true, databaseConnection: connection, temporaryRoot: root, keepTemporaryRoot: false))
        {
            using HttpClient admin = await restartedHost.CreateAdminClientAsync();
            using HttpResponseMessage readResponse = await admin.GetAsync("/api/system/config");
            string readBody = await readResponse.Content.ReadAsStringAsync();
            Assert.True(readResponse.StatusCode == HttpStatusCode.OK, $"GET /api/system/config answered {(int)readResponse.StatusCode}: {readBody}");
            using JsonDocument loaded = JsonDocument.Parse(readBody);
            Assert.Equal("full", loaded.RootElement.GetProperty("cacheDeleteMode").GetString());
        }
    }
}
