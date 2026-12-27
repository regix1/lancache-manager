using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// Version 1.10.6 can leave an administrator account beside the main one. That person may not change the connection to
/// the database, may not end the main administrator's sessions and logins with a database reset, and does not see the
/// sign-in questions of another person's prefill. The API key alone and an installation with sign-in off keep working.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SecondAdministratorTests
{
    private const string ClearLogins = "/api/system/prefill/persistent/clear-logins";

    // Each request stops at the check after the caller's own check: the password route at the external mode of this
    // host, the connection route at the missing server name. So no database is touched whoever asks.
    [Fact]
    public async Task OnlyTheMainAdministratorOrTheApiKeyReachesTheDatabaseConnectionAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient main = await host.CreateAdminClientAsync();
        using HttpClient second = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);
        using HttpClient keyOnly = host.Application.CreateClient();
        keyOnly.DefaultRequestHeaders.Add("X-Api-Key", host.Application.Services.GetRequiredService<ApiKeyService>().GetApiKey());

        var wrong = new List<string>();
        foreach ((string route, string nextCheck) in new[]
        {
            ("/api/setup/credentials", "errors.setup.externalMode"),
            ("/api/setup/external", "initialization.externalDb.errors.hostRequired")
        })
        {
            foreach ((string who, HttpClient client, bool allowed) in new[]
            {
                ("the main administrator", main, true), ("the API key", keyOnly, true), ("a second administrator", second, false)
            })
            {
                using HttpResponseMessage answer = await client.PostAsJsonAsync(route, new { });
                string body = await answer.Content.ReadAsStringAsync();
                bool passed = body.Contains(nextCheck, StringComparison.Ordinal);
                if (passed != allowed || !allowed && answer.StatusCode != HttpStatusCode.Forbidden)
                    wrong.Add($"{who} at {route} {(passed ? "passed the caller check" : "was refused")} ({(int)answer.StatusCode})");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASecondAdministratorCannotResetTheMainAdministratorsSessionsAsync()
    {
        using var host = new EndpointAuthorizationHost();
        var wrong = new List<string>();
        foreach (string[] tables in new string[][] { ["UserSessions"], [] })
        {
            // A reset of the sessions signs everybody out, so each request gets signed-in people of its own.
            using HttpClient main = await host.CreateAdminClientAsync();
            using HttpClient second = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);
            string reset = tables.Length == 0 ? "the full reset" : "the reset of the sessions";

            HttpStatusCode refused = await ResetAsync(host, second, tables);
            if (refused != HttpStatusCode.Forbidden)
                wrong.Add($"{reset} by a second administrator was answered {(int)refused}");
            using HttpResponseMessage stillSignedIn = await main.GetAsync("/api/system/schedules");
            if (stillSignedIn.StatusCode != HttpStatusCode.OK)
                wrong.Add($"{reset} by a second administrator signed the main administrator out ({(int)stillSignedIn.StatusCode})");

            using HttpClient mainAgain = await host.CreateAdminClientAsync();
            HttpStatusCode own = await ResetAsync(host, mainAgain, tables);
            if (own != HttpStatusCode.Accepted)
                wrong.Add($"{reset} by the main administrator was answered {(int)own}");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    // "Clear all logins" signs every always-on container out, the main administrator's game accounts with them.
    [Fact]
    public async Task ASecondAdministratorCannotClearEveryLoginAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient main = await host.CreateAdminClientAsync();
        using HttpClient second = await AccountHolderRouteAccessTests.CreateUserClientAsync(host, SessionType.Admin);

        using HttpResponseMessage own = await main.PostAsync(ClearLogins, content: null);
        using HttpResponseMessage refused = await second.PostAsync(ClearLogins, content: null);

        Assert.NotEqual(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.True(
            refused.StatusCode == HttpStatusCode.Forbidden,
            $"\"clear all logins\" by a second administrator was answered {(int)refused.StatusCode}");
    }

    // The session everybody shares there has no account, so it is nobody's main administrator.
    [Fact]
    public async Task WithSignInOffEverybodyMayStillResetAndClearAsync()
    {
        using var host = new EndpointAuthorizationHost(authenticationEnabled: false);
        using HttpClient anyone = host.Application.CreateClient();
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(anyone);

        using HttpResponseMessage cleared = await anyone.PostAsync(ClearLogins, content: null);
        Assert.NotEqual(HttpStatusCode.Forbidden, cleared.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, await ResetAsync(host, anyone, []));
    }

    // The question goes to the page of the person who prefills. The admins' pages get the one of an always-on
    // container, which nobody subscribes to. Battle.net and Riot ask nothing.
    [Theory]
    [InlineData(PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task TheAdministratorsSeeOnlyTheQuestionsOfAlwaysOnContainersAsync(PrefillPlatform service)
    {
        var wrong = new List<string>();
        foreach ((string owner, bool persistent, bool mainAdmin) in new[]
        {
            ("a guest", false, false), ("the main administrator", false, true), ("an always-on container", true, false)
        })
        {
            ISignalRNotificationService notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            DaemonDeps deps = PrefillLoginRunTests.NewDeps(notifications: notifications);
            var containers = new RecordingContainerGateway();
            using PrefillDaemonServiceBase daemon = PrefillContainerOrchestrationTests.BuildDaemon(service, deps, containers);
            Guid ownerUserId = Guid.NewGuid();
            var session = new DaemonSession
            {
                Id = "asks-a-question",
                UserId = ownerUserId,
                Platform = service.ToString(),
                IsPersistent = persistent,
                IsTemporary = !persistent && !mainAdmin,
                Audience = new SessionAudience(ownerUserId, MainAdminOnly: mainAdmin, OwnGroup: false),
                Status = DaemonSessionStatus.Active,
                AuthState = DaemonAuthState.LoggingIn,
                Client = new FakeReconnectDaemonClient(),
                ExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            session.SubscribedConnections.Add("the-owners-page");
            PrefillContainerOrchestrationTests.SessionsOf(daemon)[session.Id] = session;

            await DaemonTestMethods.InvokePrivateHandlerAsync(daemon, "OnCredentialChallengeAsync", session,
                new CredentialChallenge { ChallengeId = "question", CredentialType = "device-code" });

            List<(string Method, object?[] Args)> sent = ((RecordingNotificationProxy)(object)notifications).Invocations
                .Where(call => call.Args.Any(body => body?.GetType().GetProperty("challenge") is not null))
                .ToList();
            if (!sent.Any(call => call.Args.Contains("the-owners-page")))
                wrong.Add($"the question of {owner} did not reach the page that asked for the sign-in");
            bool toAdmins = sent.Any(call => !call.Args.Contains("the-owners-page"));
            if (toAdmins != persistent)
                wrong.Add($"the question of {owner} {(toAdmins ? "went to" : "did not reach")} the administrators' pages");
        }

        Assert.True(wrong.Count == 0, $"{service}: " + string.Join("; ", wrong));
    }

    /// <summary>Asks for a reset of these tables, or of everything with none, and waits for one that started.</summary>
    private static async Task<HttpStatusCode> ResetAsync(EndpointAuthorizationHost host, HttpClient client, string[] tables)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, tables.Length == 0 ? "/api/database" : "/api/database/tables");
        if (tables.Length > 0)
            request.Content = JsonContent.Create(new { tables });
        using HttpResponseMessage answer = await client.SendAsync(request);
        if (answer.StatusCode == HttpStatusCode.Accepted)
        {
            JsonElement started = await answer.Content.ReadFromJsonAsync<JsonElement>();
            await DatabaseResetPrefillSessionsHttpTests.WaitForOperationAsync(host, started.GetProperty("operationId").GetGuid());
        }
        return answer.StatusCode;
    }
}
