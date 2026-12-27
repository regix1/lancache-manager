using System.Net;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace LancacheManager.Tests;

/// <summary>
/// A plain GET carries no antiforgery token and is answered to the role "user", so any web page and any account can
/// send it. No GET route therefore starts a run, cleans the memory, connects to Steam, asks an outside service again
/// that has just answered, or writes to the database or the saved state.
/// </summary>
// The host boots the app on the suite's shared database and shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GetRoutesStartNothingTests
{
    /// <summary>GET routes that may start something, each with its reason.</summary>
    private static readonly HashSet<string> MayStart = new(StringComparer.Ordinal)
    {
        // The Logs & Cache page needs the count to show its numbers, and a count that runs is joined.
        "api/logs/service-counts",
        "api/logs/service-counts/by-datasource",
        // The list of cache domains is what the route answers; it is fetched when none is held.
        "api/status-check/domains"
    };

    [Fact]
    public async Task NoGetRouteStartsWorkOrWritesAsync()
    {
        int askedOutside = 0;
        int askedSteam = 0;
        var writes = new RecordingCommandInterceptor();
        using var host = new EndpointAuthorizationHost(testServices: services =>
        {
            services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(
                client => client.PrimaryHandler =new StubHttpMessageHandler((_, _) =>
                {
                    Interlocked.Increment(ref askedOutside);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                })));
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(writes));
            services.AddSingleton<SteamKit2Service>(app =>
            {
                CountedSteam steam = ActivatorUtilities.CreateInstance<CountedSteam>(app);
                steam.OnAsked = () => Interlocked.Increment(ref askedSteam);
                return steam;
            });
        });
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        IServiceProvider app = host.Application.Services;
        // A depot map to update from, so a check of the next update has to ask Steam.
        app.GetRequiredService<PicsDataService>().WritePicsJsonFile("""
            {"metadata":{"lastChangeNumber":100,"version":"2.8","lastUpdated":"2026-01-01T00:00:00Z"},
             "depotMappings":{"10":{"ownerId":2,"appIds":[2],"appNames":["Owner"],"discoveredAt":"2026-01-01T00:00:00Z"}}}
            """);
        using IServiceScope scope = app.CreateScope();
        (string userCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User);
        using HttpClient user = host.Application.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        user.DefaultRequestHeaders.Add("Cookie", userCookie);
        using HttpClient owner = await host.CreateAdminClientAsync();
        IUnifiedOperationTracker tracker = app.GetRequiredService<IUnifiedOperationTracker>();
        StateService state = app.GetRequiredService<StateService>();

        List<(string Route, string Url)> requests = [.. app.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(route => string.Equals(route.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && route.ActionDescriptor is ControllerActionDescriptor)
            .SelectMany(route => Urls(route).Select(url => (route.RelativePath!, url)))
            .Distinct()
            .Order()];
        Assert.NotEmpty(requests);
        // Every cache scan is refused in the first seconds, which would hide a route that starts one.
        await app.GetRequiredService<CacheScanGate>().WaitForDownloadAnswerAsync(CancellationToken.None);

        var wrong = new SortedSet<string>(StringComparer.Ordinal);
        foreach ((string person, HttpClient client) in new[] { ("a user account", user), ("the owner's browser", owner) })
        {
            foreach ((string route, string url) in requests)
            {
                HashSet<Guid> runsBefore = [.. tracker.GetRuns().Runs.Select(run => run.OperationId)];
                int steamBefore = Volatile.Read(ref askedSteam);
                string stateBefore = SavedState(state);
                writes.Clear();
                bool cleansMemory = await CollectsEveryTimeAsync(client, url);
                List<string> started = [.. tracker.GetRuns().Runs
                    .Where(run => !runsBefore.Contains(run.OperationId))
                    .Select(run => $"starts the run {run.OperationType}")];
                if (cleansMemory)
                    started.Add("cleans the memory");
                if (Volatile.Read(ref askedSteam) != steamBefore)
                    started.Add("connects to Steam");
                if (SavedState(state) != stateBefore)
                    started.Add("writes the saved state");
                started.AddRange(writes.Commands.Where(ChangesRows).Select(command => $"writes the database ({command.ReplaceLineEndings(" ")})"));
                // The request above filled any cache, so one more of the same asks outside only when it probes on demand.
                int outsideBefore = Volatile.Read(ref askedOutside);
                using (HttpResponseMessage again = await client.GetAsync(url))
                {
                    if (Volatile.Read(ref askedOutside) != outsideBefore)
                        started.Add("asks an outside service again");
                }

                if (!MayStart.Contains(route))
                    wrong.UnionWith(started.Distinct().Select(what => $"GET /{url} from {person} {what}"));
            }
        }

        // Each way to notice a start works in this host, so silence above means nothing was started.
        int steamSeen = Volatile.Read(ref askedSteam);
        state.UpdateState(saved => saved.LastViabilityCheck = null);
        await app.GetRequiredService<SteamKit2Service>().CheckViabilityAsync(CancellationToken.None);
        Assert.NotEqual(steamSeen, Volatile.Read(ref askedSteam));
        int outsideSeen = Volatile.Read(ref askedOutside);
        using (HttpClient outside = app.GetRequiredService<IHttpClientFactory>().CreateClient())
        using (HttpResponseMessage answered = await outside.GetAsync(new Uri("http://outside.invalid/")))
        {
            Assert.NotEqual(outsideSeen, Volatile.Read(ref askedOutside));
        }
        writes.Clear();
        await host.NewAccountAsync();
        Assert.Contains(writes.Commands, ChangesRows);

        // The pages of the role "user" show both values.
        foreach (string url in new[] { "/api/cache/size", "/api/steam-api-keys/status" })
        {
            using HttpResponseMessage read = await user.GetAsync(url);
            if (!read.IsSuccessStatusCode)
                wrong.Add($"GET {url} no longer answers a user account ({(int)read.StatusCode})");
        }

        Assert.True(wrong.Count == 0, "a plain GET starts work or writes: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The route with a value in every place of its path and a member of each enumeration it reads, once as a page
    /// asks for it and once with every switch in its query turned on.
    /// </summary>
    internal static IEnumerable<string> Urls(ApiDescription route)
    {
        string path = route.RelativePath!;
        var query = new List<string>();
        var switches = new List<string>();
        foreach (ApiParameterDescription parameter in route.ParameterDescriptions)
        {
            Type type = Nullable.GetUnderlyingType(parameter.Type) ?? parameter.Type;
            if (parameter.Source.Id == "Path")
            {
                string value = type == typeof(Guid) ? Guid.NewGuid().ToString() : type == typeof(string) ? "steam" : "1";
                path = path.Replace($"{{{parameter.Name}}}", value, StringComparison.Ordinal);
            }
            else if (parameter.Source.Id == "Query" && type.IsEnum)
            {
                query.Add($"{parameter.Name}={Enum.GetNames(type)[0]}");
            }
            else if (parameter.Source.Id == "Query" && type == typeof(bool))
            {
                switches.Add($"{parameter.Name}=true");
            }
        }

        yield return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
        if (switches.Count > 0)
            yield return $"{path}?{string.Join('&', query.Concat(switches))}";
    }

    /// <summary>
    /// Sends the request and tells whether it forces a full memory collection. The runtime also collects by itself,
    /// so only a request that does it five times out of five counts.
    /// </summary>
    private static async Task<bool> CollectsEveryTimeAsync(HttpClient client, string url)
    {
        for (int sent = 0; sent < 5; sent++)
        {
            int before = GC.CollectionCount(2);
            using HttpResponseMessage response = await client.GetAsync(url);
            if (GC.CollectionCount(2) == before)
                return false;
        }
        return true;
    }

    /// <summary>
    /// A change of any table but three: the sessions, whose last use the sign-in check records on every request; the run
    /// history, which a run writes when it ends, during a later request, while the run itself is noticed when it starts;
    /// and the stored sum of the detected games, which a read of the dashboard adds up again when it is missing.
    /// </summary>
    private static bool ChangesRows(string command)
        => (command.Contains("INSERT INTO", StringComparison.Ordinal)
                || command.Contains("UPDATE \"", StringComparison.Ordinal)
                || command.Contains("DELETE FROM", StringComparison.Ordinal))
            && !command.Contains("\"UserSessions\"", StringComparison.Ordinal)
            && !command.Contains("\"ScheduleExecutions\"", StringComparison.Ordinal)
            && !command.Contains("\"CachedDetectionSummaries\"", StringComparison.Ordinal);

    private static string SavedState(StateService state)
        => System.Text.Json.JsonSerializer.Serialize(state.GetState());

    /// <summary>The app's Steam service, with the question it asks Steam counted and answered here.</summary>
    private sealed class CountedSteam(
        ILogger<SteamKit2Service> logger,
        IServiceScopeFactory scopes,
        SteamService steamService,
        PicsDataService depotMap,
        StateService stateService,
        IHttpClientFactory httpClients,
        ISignalRNotificationService notifications,
        SteamWebApiService steamWebApiService,
        SteamAuthStorageService steamAuthRepository,
        IUnifiedOperationTracker operationTracker,
        PrefillCacheService prefillCache)
        : SteamKit2Service(logger, scopes, steamService, depotMap, stateService, httpClients,
            notifications, steamWebApiService, steamAuthRepository, operationTracker, prefillCache)
    {
        public Action? OnAsked { get; set; }

        internal override Task<(uint CurrentChangeNumber, bool RequiresFullScan)> CheckChangesAsync(
            uint changeNumberToCheck, CancellationToken cancellationToken)
        {
            OnAsked?.Invoke();
            return Task.FromResult((changeNumberToCheck + 1, false));
        }
    }
}
