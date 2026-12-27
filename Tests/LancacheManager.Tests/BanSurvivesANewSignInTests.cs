using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// An admin bans the person of a prefill session. A guest who starts again in the same browser and an account that signs
/// in again anywhere stay banned on every prefill service. The ban stays one entry, and lifting it ends all of it.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class BanSurvivesANewSignInTests
{
    private const string Banned = "errors.prefill.banned";
    private static readonly Uri App = new("http://localhost");

    [Theory]
    [InlineData("a guest starts again from an open sign-in screen", null)]
    [InlineData("a guest signs out and starts again", null)]
    [InlineData("a guest starts again after the guest time ended", null)]
    [InlineData("an account signs out and in again", null)]
    [InlineData("an account signs in on another device", null)]
    [InlineData("an account signs out and in again", "the-game-account")]
    public async Task ABannedPersonStaysBannedAfterANewSignInAsync(string signIn, string? gameAccount)
    {
        using var host = new EndpointAuthorizationHost();
        TurnGuestPrefillOn(host);
        using HttpClient admin = await host.CreateAdminClientAsync();
        bool isGuest = signIn.StartsWith("a guest", StringComparison.Ordinal);
        (string Username, string Password)? account = isGuest ? null : await host.NewAccountAsync();
        var cookies = new CookieContainer();
        using HttpClient browser = host.Application.CreateDefaultClient(App, new CookieContainerHandler(cookies));
        await SignInAsync(host, browser, account);
        Guid first = await AccountHolderRouteAccessTests.SessionIdAsync(browser);
        await BanAsync(host, admin, first, gameAccount);

        if (signIn.Contains("signs out", StringComparison.Ordinal))
        {
            await EndpointAuthorizationHost.PrimeAntiforgeryAsync(browser);
            using HttpResponseMessage signedOut = await browser.PostAsync("/api/auth/logout", content: null);
            Assert.Equal(HttpStatusCode.OK, signedOut.StatusCode);
        }
        else if (signIn.EndsWith("time ended", StringComparison.Ordinal))
        {
            // The browser drops the session cookie at the end of the guest session.
            await using (AppDbContext context = await UsernameCaseTests.NewContextAsync(host))
            {
                (await context.UserSessions.SingleAsync(row => row.Id == first)).ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
                await context.SaveChangesAsync();
            }
            Cookie session = Assert.Single(cookies.GetCookies(App), cookie => cookie.Name == "LancacheManager.Session");
            session.Expired = true;
        }
        CookieContainer cookiesAfter = signIn.EndsWith("another device", StringComparison.Ordinal) ? new CookieContainer() : cookies;
        using HttpClient browserAfter = host.Application.CreateDefaultClient(App, new CookieContainerHandler(cookiesAfter));
        await SignInAsync(host, browserAfter, account);
        Guid again = await AccountHolderRouteAccessTests.SessionIdAsync(browserAfter);
        Assert.NotEqual(first, again);

        PrefillPlatform[] services = Enum.GetValues<PrefillPlatform>();
        var free = new List<PrefillPlatform>();
        foreach (PrefillPlatform service in services)
        {
            if (await RefusalAsync(host, service, again, cookiesAfter.GetCookieHeader(App)) != Banned)
                free.Add(service);
        }
        Assert.True(free.Count == 0, $"{signIn}: the ban is gone for {string.Join(", ", free)}");

        await LiftTheBanAsync(admin);
        foreach (PrefillPlatform service in services)
            Assert.NotEqual(Banned, await RefusalAsync(host, service, again, cookiesAfter.GetCookieHeader(App)));
    }

    // A ban from the list of prefill sessions never locks out the account that owns the installation.
    [Fact]
    public async Task ABanOfTheMainAdministratorsPrefillLeavesTheAccountFreeAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient admin = await host.CreateAdminClientAsync();
        await RemoveEveryBanAsync(host);
        string prefillId = await AddPrefillAsync(host, await AccountHolderRouteAccessTests.SessionIdAsync(admin), "the-game-account");
        // Whether this ban is refused or names the game account alone is open.
        using HttpResponseMessage answer = await admin.PostAsJsonAsync($"/api/prefill-admin/bans/by-session/{prefillId}", new BanRequest());
        Assert.True((int)answer.StatusCode < 500, $"the ban was answered {(int)answer.StatusCode}");

        using HttpClient signedInAgain = await host.CreateAdminClientAsync();
        Guid again = await AccountHolderRouteAccessTests.SessionIdAsync(signedInAgain);
        foreach (PrefillPlatform service in Enum.GetValues<PrefillPlatform>())
            Assert.NotEqual(Banned, await RefusalAsync(host, service, again));
    }

    internal static void TurnGuestPrefillOn(EndpointAuthorizationHost host)
    {
        StateService state = host.Application.Services.GetRequiredService<StateService>();
        state.SetSetupCompleted(true);
        state.SetGuestPrefillEnabledByDefault(true);
        state.SetEpicGuestPrefillEnabledByDefault(true);
        state.SetBattleNetGuestPrefillEnabledByDefault(true);
        state.SetRiotGuestPrefillEnabledByDefault(true);
        state.SetXboxGuestPrefillEnabledByDefault(true);
    }

    /// <summary>"Continue as guest" with no account, the sign-in form with one.</summary>
    internal static async Task SignInAsync(
        EndpointAuthorizationHost host, HttpClient browser, (string Username, string Password)? account)
    {
        await EndpointAuthorizationHost.PrimeAntiforgeryAsync(browser);
        using HttpResponseMessage answer = account is { } person
            ? await browser.PostAsJsonAsync("/api/auth/login", new LoginRequest
            {
                ApiKey = host.Application.Services.GetRequiredService<ApiKeyService>().GetApiKey(),
                Username = person.Username,
                Password = person.Password
            })
            : await browser.PostAsync("/api/auth/guest", content: null);
        Assert.True(answer.IsSuccessStatusCode, $"the sign-in was answered {(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
    }

    /// <summary>
    /// The admin bans the person of this session on the Prefill Sessions page: by a Steam prefill with a game account,
    /// by a Battle.net prefill without one.
    /// </summary>
    internal static async Task BanAsync(EndpointAuthorizationHost host, HttpClient admin, Guid person, string? gameAccount)
    {
        await RemoveEveryBanAsync(host);
        string prefillId = await AddPrefillAsync(host, person, gameAccount);
        using HttpResponseMessage answer = await admin.PostAsJsonAsync($"/api/prefill-admin/bans/by-session/{prefillId}", new BanRequest());
        Assert.True(answer.IsSuccessStatusCode, $"the ban was answered {(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
    }

    /// <summary>The hosts of this suite share one database, and each test reads its own ban.</summary>
    private static async Task RemoveEveryBanAsync(EndpointAuthorizationHost host)
    {
        await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
        await context.BannedPrefillUsers.ExecuteDeleteAsync();
    }

    private static async Task<string> AddPrefillAsync(EndpointAuthorizationHost host, Guid person, string? gameAccount)
    {
        string prefillId = "banned-" + Guid.NewGuid().ToString("N")[..8];
        PrefillSession prefill = DatabaseResetPrefillSessionsTests.NewSession(prefillId, PrefillSessionStatus.Canceled, DateTime.UtcNow);
        prefill.CreatedBySessionId = person;
        prefill.AccountUsername = gameAccount;
        prefill.Platform = gameAccount is null ? PrefillPlatform.BattleNet : PrefillPlatform.Steam;
        await using AppDbContext context = await UsernameCaseTests.NewContextAsync(host);
        context.PrefillSessions.Add(prefill);
        await context.SaveChangesAsync();
        return prefillId;
    }

    /// <summary>The ban is one entry in the admin's list, and one click lifts it.</summary>
    internal static async Task LiftTheBanAsync(HttpClient admin)
    {
        JsonElement ban = Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/prefill-admin/bans")).EnumerateArray());
        using HttpResponseMessage lifted = await admin.PostAsync(
            $"/api/prefill-admin/bans/{ban.GetProperty("id").GetInt64()}/lift", content: null);
        Assert.Equal(HttpStatusCode.OK, lifted.StatusCode);
    }

    /// <summary>
    /// Opens a prefill for this session and returns the key of the refusal. This host has no Docker, so a person who
    /// is not banned is refused with another key.
    /// </summary>
    private static async Task<string?> RefusalAsync(
        EndpointAuthorizationHost host, PrefillPlatform service, Guid person, string? cookies = null)
    {
        using IServiceScope scope = host.Application.Services.CreateScope();
        return (await PrefillContainerOrchestrationTests.OpenPrefillAsync(scope.ServiceProvider, service, person, cookies)).StageKey;
    }
}
