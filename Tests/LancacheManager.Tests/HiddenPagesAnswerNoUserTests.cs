using System.Net;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// The Management page shows an account with the role "user" only its settings and the prefill sessions. The routes
/// that only the other sections read refuse that role: they name the games of the administrator's own accounts, the
/// main administrator, saved log lines and the clients an administrator hid. The pages the role has go on working.
/// </summary>
// The host boots the app on the suite's shared database and shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class HiddenPagesAnswerNoUserTests
{
    private const string Container = "/api/system/prefill/persistent";
    private const string Game = "Quiet Harbor Simulator";
    private const string MainAdministrator = "quiet-harbor-owner";
    private const string ShownClient = "10.231.78.21";
    private const string HiddenClient = "10.231.78.22";
    private const string SecondHiddenClient = "10.231.78.23";
    private const string Note = "the machine in the back office";

    /// <summary>
    /// Each route that only a hidden page reads, with what the administrator's answer names, or null where this
    /// installation has nothing to show there. <c>{run}</c> and <c>{group}</c> stand for the ids of the seeded rows.
    /// </summary>
    private static readonly (string Path, string? Names)[] Refused =
    [
        .. Enum.GetValues<PrefillPlatform>()
            .Select(service => ($"{Container}/games?service={service}", service == PrefillPlatform.Steam ? Game : null)),
        ($"{Container}/runs?service=Steam", null),
        ($"{Container}/runs/{{run}}/failed-games?service=Steam", Game),
        ("/api/epic/game-mappings", Game),
        ("/api/epic/game-mappings/search?q=quiet", Game),
        ("/api/xbox/game-mappings", Game),
        ("/api/xbox/game-mappings/search?q=Quiet", Game),
        ($"/api/system/schedules/history?search={MainAdministrator}", MainAdministrator),
        ("/api/cache/corruption/history/{run}/services/steam", null),
        ("/api/cache/services/steam/corruption?scanId={run}", null),
        ("/api/client-groups/mapping", HiddenClient),
        ("/api/client-groups/{group}", HiddenClient),
        ("/api/stats/clients?includeExcluded=true", HiddenClient),
        ("/api/stats/exclusions", HiddenClient)
    ];

    /// <summary>Routes that a page of the role "user" reads.</summary>
    private static readonly string[] Kept =
    [
        $"{Container}/list",
        "/api/accounts",
        "/api/client-groups",
        "/api/prefill-admin/sessions",
        "/api/sessions",
        "/api/stats/clients",
        "/api/system/schedules"
    ];

    [Fact]
    public async Task ARouteOfAHiddenPageRefusesAUserAccountAsync()
    {
        (IDaemonClient client, PersistentLoginSessionPinningTests.RecordingDaemonClientProxy recorder) =
            PersistentLoginSessionPinningTests.CreateRecordingClient(challenge: null);
        recorder.Games = () => Task.FromResult(new List<OwnedGame> { new() { AppId = "731", Name = Game } });
        (TestableSteamDaemonService daemon, _) = TestableSteamDaemonService.CreateSessionWithClient(client);
        using var host = new EndpointAuthorizationHost(
            testServices: services => services.AddSingleton<SteamDaemonService>(daemon));
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        Guid run = await SeedGamesAsync(host);
        await SeedClientsAsync(host);
        using HttpClient user = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);
        using HttpClient administrator = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);
        long group = await GroupAsync(host, "hidden-one", null, HiddenClient);

        var wrong = new List<string>();
        foreach ((string route, string? names) in Refused)
        {
            string path = route
                .Replace("{run}", run.ToString(), StringComparison.Ordinal)
                .Replace("{group}", $"{group}", StringComparison.Ordinal);
            using HttpResponseMessage own = await administrator.GetAsync(path);
            Assert.True(own.StatusCode != HttpStatusCode.Forbidden, $"GET {path} refuses an administrator");
            if (names is not null)
                Assert.Contains(names, await own.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using HttpResponseMessage answer = await user.GetAsync(path);
            if (names is not null && (await answer.Content.ReadAsStringAsync()).Contains(names, StringComparison.Ordinal))
                wrong.Add($"GET {route} names \"{names}\"");
            else if (answer.StatusCode != HttpStatusCode.Forbidden)
                wrong.Add($"GET {route} is answered {(int)answer.StatusCode}, not refused");
        }
        foreach (string path in Kept)
        {
            using HttpResponseMessage answer = await user.GetAsync(path);
            if (answer.StatusCode != HttpStatusCode.OK)
                wrong.Add($"GET {path}, which a page of this role reads, is answered {(int)answer.StatusCode}");
        }
        string clients = await user.GetStringAsync("/api/stats/clients");
        if (!clients.Contains(ShownClient, StringComparison.Ordinal) || clients.Contains(HiddenClient, StringComparison.Ordinal))
            wrong.Add("GET /api/stats/clients no longer lists exactly the clients that are shown");

        Assert.True(wrong.Count == 0, "for an account with the role \"user\": " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The Dashboard and the Downloads page label clients with the nicknames of this list, a guest's too while guests
    /// may see nicknames. Only an administrator, whose edit dialog reads the same list, sees the hidden clients in it
    /// and the note on a nickname.
    /// </summary>
    [Fact]
    public async Task TheNicknameListLeavesOutTheHiddenClientsAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        await SeedClientsAsync(host);
        host.Application.Services.GetRequiredService<StateService>()
            .UpdateState(state => state.DefaultGuestShowClientNicknames = true);
        using HttpClient user = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);
        using HttpClient administrator = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);
        using HttpClient guest = await host.CreateGuestClientAsync();
        string mark = Guid.NewGuid().ToString("N")[..12];
        string mixed = $"mixed-{mark}";
        string allHidden = $"hidden-{mark}";
        await GroupAsync(host, mixed, Note, ShownClient, HiddenClient);
        await GroupAsync(host, allHidden, null, SecondHiddenClient);

        string full = await administrator.GetStringAsync("/api/client-groups");
        foreach (string value in new[] { mixed, allHidden, Note, ShownClient, HiddenClient, SecondHiddenClient })
        {
            Assert.Contains(value, full, StringComparison.Ordinal);
        }
        var wrong = new List<string>();
        foreach ((string person, HttpClient client) in new[] { ("an account with the role \"user\"", user), ("a guest", guest) })
        {
            using HttpResponseMessage answer = await client.GetAsync("/api/client-groups");
            string body = await answer.Content.ReadAsStringAsync();
            if (!body.Contains(mixed, StringComparison.Ordinal) || !body.Contains(ShownClient, StringComparison.Ordinal))
                wrong.Add($"{person} no longer gets the nickname of a client that is shown ({(int)answer.StatusCode})");
            foreach (string value in new[] { allHidden, Note, HiddenClient, SecondHiddenClient }
                .Where(value => body.Contains(value, StringComparison.Ordinal)))
            {
                wrong.Add($"{person} reads \"{value}\"");
            }
        }

        Assert.True(wrong.Count == 0, "GET /api/client-groups: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// The stored pictures cover the Epic lists of every connected account, so naming each one would list those
    /// libraries. An Epic game is named once a download or a detected cache entry has it, which the Downloads page
    /// needs for its pictures.
    /// </summary>
    [Fact]
    public async Task AnEpicPictureIsListedOnlyForAGameTheCacheSawAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        string mark = Guid.NewGuid().ToString("N");
        string owned = $"owned-{mark}";
        string downloaded = $"downloaded-{mark}";
        string detected = $"detected-{mark}";
        DateTime now = DateTime.UtcNow;
        await using (AppDbContext seed = await UsernameCaseTests.NewContextAsync(host))
        {
            seed.GameImages.AddRange(new[] { owned, downloaded, detected }
                .Select(id => new GameImage { AppId = id, Service = "epicgames", ImageData = [1, 2, 3], FetchedAtUtc = now }));
            Download download = NewDownload("10.231.78.10", now);
            download.EpicAppId = downloaded;
            seed.Downloads.Add(download);
            seed.CachedGameDetections.Add(new CachedGameDetection { GameName = detected, Service = "epicgames", EpicAppId = detected });
            await seed.SaveChangesAsync();
        }
        using HttpClient user = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.User);
        using HttpClient guest = await host.CreateGuestClientAsync();

        var wrong = new List<string>();
        foreach ((string person, HttpClient client) in new[] { ("an account with the role \"user\"", user), ("a guest", guest) })
        {
            using HttpResponseMessage available = await client.GetAsync("/api/game-images/available");
            string body = await available.Content.ReadAsStringAsync();
            if (body.Contains(owned, StringComparison.Ordinal))
                wrong.Add($"{person} reads the id of an Epic game that nobody downloaded here");
            foreach (string seen in new[] { downloaded, detected }.Where(id => !body.Contains(id, StringComparison.Ordinal)))
            {
                wrong.Add($"{person} no longer finds the picture of {seen}");
            }
            using HttpResponseMessage picture = await client.GetAsync($"/api/game-images/epic/{downloaded}/header");
            if (picture.StatusCode != HttpStatusCode.OK)
                wrong.Add($"the picture of a downloaded Epic game is answered {(int)picture.StatusCode} to {person}");
        }

        Assert.True(wrong.Count == 0, "GET /api/game-images/available: " + string.Join("; ", wrong));
    }

    /// <summary>
    /// A game of the administrator's in the Epic and in the Xbox list, one that failed in a finished run of the
    /// always-on container, and a schedule run the main administrator started. The id of the finished run is returned.
    /// </summary>
    private static async Task<Guid> SeedGamesAsync(EndpointAuthorizationHost host)
    {
        DateTime now = DateTime.UtcNow;
        Guid run = Guid.NewGuid();
        string sessionId = run.ToString("N")[..16];
        PrefillSession session = DatabaseResetPrefillSessionsTests.NewSession(sessionId, PrefillSessionStatus.Cleaned, now);
        session.IsPersistent = true;
        PrefillRun finished = DatabaseResetPrefillSessionsTests.NewRun(run, sessionId, now, now.AddMinutes(-5));
        finished.State = "completed";
        PrefillHistoryEntry failed = DatabaseResetPrefillSessionsTests.NewEntry(
            "731", sessionId, run, PrefillHistoryEntryStatus.Failed, now);
        failed.AppName = Game;
        await using AppDbContext seed = await UsernameCaseTests.NewContextAsync(host);
        seed.PrefillSessions.Add(session);
        seed.PrefillRuns.Add(finished);
        seed.PrefillHistoryEntries.Add(failed);
        seed.EpicGameMappings.Add(new EpicGameMapping { AppId = $"epic-{sessionId}", Name = Game });
        seed.XboxGameMappings.Add(new XboxGameMapping { ProductId = $"X{sessionId}"[..12], Title = Game });
        seed.ScheduleExecutions.Add(new ScheduleExecution
        {
            OperationId = run,
            ServiceKey = "cacheSizeScan",
            Status = OperationStatus.Completed,
            Trigger = RunTrigger.Manual,
            ActorKind = ScheduleActorKind.Account,
            AccountId = Guid.NewGuid(),
            Username = MainAdministrator,
            StartedAt = now.AddMinutes(-3),
            CompletedAt = now.AddMinutes(-2)
        });
        await seed.SaveChangesAsync();
        return run;
    }

    /// <summary>One client that is shown and two an administrator hid, each with a download.</summary>
    private static async Task SeedClientsAsync(EndpointAuthorizationHost host)
    {
        string[] hidden = [HiddenClient, SecondHiddenClient];
        await using (AppDbContext seed = await UsernameCaseTests.NewContextAsync(host))
        {
            // Both tests that need these clients put them into their own nicknames.
            await seed.ClientGroups
                .Where(group => group.Members.Any(member => member.ClientIp == ShownClient || hidden.Contains(member.ClientIp)))
                .ExecuteDeleteAsync();
            seed.Downloads.AddRange(hidden.Append(ShownClient).Select(client => NewDownload(client, DateTime.UtcNow)));
            await seed.SaveChangesAsync();
        }
        host.Application.Services.GetRequiredService<StateService>().SetExcludedClientRules(
            [.. hidden.Select(client => new ClientExclusionRule { Ip = client, Mode = ClientExclusionModes.Hide })]);
    }

    /// <summary>A nickname for the clients, whose id is returned.</summary>
    private static async Task<long> GroupAsync(EndpointAuthorizationHost host, string nickname, string? note, params string[] clients)
    {
        var group = new ClientGroup
        {
            Nickname = nickname,
            Description = note,
            CreatedAtUtc = DateTime.UtcNow,
            Members = [.. clients.Select(client => new ClientGroupMember { ClientIp = client, AddedAtUtc = DateTime.UtcNow })]
        };
        await using AppDbContext seed = await UsernameCaseTests.NewContextAsync(host);
        seed.ClientGroups.Add(group);
        await seed.SaveChangesAsync();
        return group.Id;
    }

    internal static Download NewDownload(string client, DateTime now) => new()
    {
        Service = "epicgames",
        ClientIp = client,
        StartTimeUtc = now.AddMinutes(-2),
        EndTimeUtc = now.AddMinutes(-1),
        // More than any other client of the shared database, so the list's limit keeps it.
        CacheHitBytes = 1L << 50
    };
}
