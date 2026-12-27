using System.Net;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using HubOverLongPolling = LancacheManager.Tests.DownloadHubCookieConnectionTests.HubOverLongPolling;

namespace LancacheManager.Tests;

/// <summary>
/// A guest has no account, so a ban holds the browser. It holds however the browser came to its present guest session,
/// and it ends the prefill that session runs. Every start is the page's own request, and every prefill is opened over
/// the live connection with the cookies the browser holds then.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class BannedGuestStaysBannedInTheBrowserTests
{
    private const string Banned = "errors.prefill.banned";
    // The host of the first test has no Docker, so a guest who is not banned gets this far.
    private const string NotBanned = "errors.prefill.dockerUnavailable";
    private const string Opened = "an open prefill";
    private const string BattleNetHub = "/hubs/battlenet-prefill-daemon";
    private const string RiotHub = "/hubs/riot-prefill-daemon";
    private static readonly Uri App = new("http://localhost");
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>How the banned guest starts again.</summary>
    public enum StartsAgain
    {
        AfterALostAnswer,
        TwiceAtOnceAndTheFirstAnswerArrivesLast,
        TwiceAtOnceAndTheSecondAnswerArrivesLast,
        WithOnlyTheSessionCookie,
        AfterALostAnswerAndARestart,
        MoreThanTenTimes
    }

    /// <summary>When the ban arrives, seen from the prefill of the guest's present session.</summary>
    public enum BanArrives
    {
        BeforeItIsOpened,
        WhileItsContainerStarts,
        WhileItRuns
    }

    [Theory]
    [InlineData(StartsAgain.AfterALostAnswer)]
    [InlineData(StartsAgain.TwiceAtOnceAndTheFirstAnswerArrivesLast)]
    [InlineData(StartsAgain.TwiceAtOnceAndTheSecondAnswerArrivesLast)]
    [InlineData(StartsAgain.WithOnlyTheSessionCookie)]
    [InlineData(StartsAgain.AfterALostAnswerAndARestart)]
    [InlineData(StartsAgain.MoreThanTenTimes)]
    public async Task ABannedGuestWhoStartsAgainIsStillBannedAsync(StartsAgain how)
    {
        string root = Path.Combine(Path.GetTempPath(), $"lm-banned-guest-{Guid.NewGuid():N}");
        bool restarts = how == StartsAgain.AfterALostAnswerAndARestart;
        EndpointAuthorizationHost host = new(temporaryRoot: root, keepTemporaryRoot: restarts);
        HttpClient admin = await host.CreateAdminClientAsync();
        try
        {
            BanSurvivesANewSignInTests.TurnGuestPrefillOn(host);
            CookieContainer browser = await StartGuestAsync(host, new CookieContainer());
            CookieContainer somebodyElse = await StartGuestAsync(host, new CookieContainer());
            Assert.Empty(await OtherAnswersAsync(host, browser, NotBanned));
            if (how == StartsAgain.WithOnlyTheSessionCookie)
            {
                // What a browser holds whose guest session an earlier version made.
                Cookie session = Assert.Single(browser.GetCookies(App), cookie => cookie.Name == "LancacheManager.Session");
                browser = new CookieContainer();
                browser.Add(App, session);
            }
            await BanSurvivesANewSignInTests.BanAsync(host, admin, await SessionIdAsync(host, browser), gameAccount: null);

            switch (how)
            {
                case StartsAgain.AfterALostAnswer:
                    await StartGuestAsync(host, browser);
                    break;
                case StartsAgain.AfterALostAnswerAndARestart:
                    await StartGuestAsync(host, browser);
                    admin.Dispose();
                    host.Dispose();
                    host = new EndpointAuthorizationHost(temporaryRoot: root);
                    admin = await host.CreateAdminClientAsync();
                    break;
                case StartsAgain.TwiceAtOnceAndTheFirstAnswerArrivesLast:
                case StartsAgain.TwiceAtOnceAndTheSecondAnswerArrivesLast:
                    // Both windows send the cookies the browser held before either answer.
                    CookieContainer first = await StartGuestAsync(host, browser);
                    CookieContainer second = await StartGuestAsync(host, browser);
                    bool firstIsLast = how == StartsAgain.TwiceAtOnceAndTheFirstAnswerArrivesLast;
                    browser.Add(App, (firstIsLast ? second : first).GetCookies(App));
                    browser.Add(App, (firstIsLast ? first : second).GetCookies(App));
                    break;
                case StartsAgain.MoreThanTenTimes:
                    for (int start = 0; start < 11; start++)
                        browser = await StartGuestAsync(host, browser);
                    break;
            }
            if (how is not (StartsAgain.TwiceAtOnceAndTheFirstAnswerArrivesLast or StartsAgain.TwiceAtOnceAndTheSecondAnswerArrivesLast))
                browser = await StartGuestAsync(host, browser);

            List<string> free = await OtherAnswersAsync(host, browser, Banned);
            Assert.True(free.Count == 0, $"{how}: the banned guest is free again: {string.Join("; ", free)}");
            List<string> touched = await OtherAnswersAsync(host, somebodyElse, NotBanned);
            Assert.True(touched.Count == 0, $"{how}: the ban reached another guest: {string.Join("; ", touched)}");

            await BanSurvivesANewSignInTests.LiftTheBanAsync(admin);
            List<string> held = await OtherAnswersAsync(host, browser, NotBanned);
            Assert.True(held.Count == 0, $"{how}: the guest is not free after the ban was lifted: {string.Join("; ", held)}");
        }
        finally
        {
            admin.Dispose();
            host.Dispose();
        }
    }

    // The browser keeps what it knows of the banned guest, but the person who signs in there has an account of their own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccountOnTheBrowserOfABannedGuestStillPrefillsAsync(bool bannedBeforeTheSignIn)
    {
        using var host = new EndpointAuthorizationHost();
        BanSurvivesANewSignInTests.TurnGuestPrefillOn(host);
        using HttpClient admin = await host.CreateAdminClientAsync();
        (string Username, string Password) account = await host.NewAccountAsync();
        CookieContainer browser = await StartGuestAsync(host, new CookieContainer());
        Guid guest = await SessionIdAsync(host, browser);

        if (bannedBeforeTheSignIn)
            await BanSurvivesANewSignInTests.BanAsync(host, admin, guest, gameAccount: null);
        using (HttpClient page = NewClient(host, browser))
            await BanSurvivesANewSignInTests.SignInAsync(host, page, account);
        Assert.NotEqual(guest, await SessionIdAsync(host, browser));
        if (!bannedBeforeTheSignIn)
            await BanSurvivesANewSignInTests.BanAsync(host, admin, guest, gameAccount: null);

        List<string> refused = await OtherAnswersAsync(host, browser, NotBanned);
        Assert.True(refused.Count == 0, $"the guest's ban reached the account: {string.Join("; ", refused)}");

        browser = await StartGuestAsync(host, browser);
        List<string> free = await OtherAnswersAsync(host, browser, Banned);
        Assert.True(free.Count == 0, $"the guest is free after an account was signed in here: {string.Join("; ", free)}");
    }

    // The guest prefilled, started again in the same browser and prefills now. The admin bans by the first row, which
    // names the session the browser has left.
    [Theory]
    [InlineData(BanArrives.BeforeItIsOpened)]
    [InlineData(BanArrives.WhileItsContainerStarts)]
    [InlineData(BanArrives.WhileItRuns)]
    public async Task ABanFromAnOlderRowEndsThePrefillThatRunsNowAsync(BanArrives when)
    {
        using var doubles = new PrefillContainerOrchestrationTests();
        Dictionary<PrefillPlatform, RecordingContainerGateway> containers =
            Enum.GetValues<PrefillPlatform>().ToDictionary(service => service, _ => new RecordingContainerGateway());
        using var host = new EndpointAuthorizationHost(testServices: services =>
        {
            services.AddSingleton<SteamDaemonService>(app => (SteamDaemonService)NewDaemon(app, PrefillPlatform.Steam));
            services.AddSingleton<EpicPrefillDaemonService>(app => (EpicPrefillDaemonService)NewDaemon(app, PrefillPlatform.Epic));
            services.AddSingleton<XboxPrefillDaemonService>(app => (XboxPrefillDaemonService)NewDaemon(app, PrefillPlatform.Xbox));
            services.AddSingleton<BattleNetDaemonService>(app => (BattleNetDaemonService)NewDaemon(app, PrefillPlatform.BattleNet));
            services.AddSingleton<RiotDaemonService>(app => (RiotDaemonService)NewDaemon(app, PrefillPlatform.Riot));
        });
        BanSurvivesANewSignInTests.TurnGuestPrefillOn(host);
        using HttpClient admin = await host.CreateAdminClientAsync();
        using IServiceScope scope = host.Application.Services.CreateScope();
        (string adminCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.Admin);
        using HubOverLongPolling adminPage = await LiveEventsReachOnlyWhoTheyConcernTests.ConnectAsync(host, adminCookie);

        CookieContainer browser = await StartGuestAsync(host, new CookieContainer());
        Guid older = await SessionIdAsync(host, browser);
        browser = await StartGuestAsync(host, browser);
        Guid present = await SessionIdAsync(host, browser);
        Assert.NotEqual(older, present);
        CookieContainer somebodyElse = await StartGuestAsync(host, new CookieContainer());
        Guid other = await SessionIdAsync(host, somebodyElse);
        using SignedInHubSocket otherPage = await ConnectAsync(host, RiotHub, somebodyElse.GetCookieHeader(App));
        AssertOpened(await OpenPrefillAsync(otherPage));
        string othersContainer = Assert.Single(
            host.Application.Services.GetRequiredService<RiotDaemonService>().GetUserSessions(other)).ContainerId;

        string[] hubs = when == BanArrives.WhileItsContainerStarts ? [BattleNetHub] : PrefillHubs(host);
        var pages = new List<SignedInHubSocket>();
        try
        {
            foreach (string hub in hubs)
                pages.Add(await ConnectAsync(host, hub, browser.GetCookieHeader(App)));
            containers[PrefillPlatform.BattleNet].HoldStartContainer = when == BanArrives.WhileItsContainerStarts;
            Task<JsonElement>? opening = null;
            if (when == BanArrives.WhileItsContainerStarts)
            {
                opening = OpenPrefillAsync(pages[0]);
                await containers[PrefillPlatform.BattleNet].StartContainerEntered.Task.WaitAsync(Bound);
            }
            else if (when == BanArrives.WhileItRuns)
            {
                foreach (SignedInHubSocket page in pages)
                    AssertOpened(await OpenPrefillAsync(page));
                Assert.Equal(hubs.Length, GuestsContainers());
            }

            Task banning = BanSurvivesANewSignInTests.BanAsync(host, admin, older, gameAccount: null);
            // The admin's page hears of the ban once it is stored, while the prefills it ends may still be stopping.
            Assert.True(await adminPage.ReceivedAsync(SignalREvents.PrefillBansChanged), "the admin's page never heard of the ban");
            containers[PrefillPlatform.BattleNet].ReleaseStartContainer.TrySetResult();
            await banning.WaitAsync(Bound);

            var wrong = new List<string>();
            if (opening is not null && AnswerOf(await opening) == Opened)
                wrong.Add("the held start hands the banned guest a running prefill");
            int left = GuestsContainers();
            if (left > 0)
                wrong.Add($"{left} prefill container(s) of the banned guest still run");
            foreach ((SignedInHubSocket page, string hub) in pages.Zip(hubs))
            {
                string answer = AnswerOf(await OpenPrefillAsync(page));
                if (answer != Banned)
                    wrong.Add($"{hub} answers the banned guest with {answer}");
            }
            if (!containers[PrefillPlatform.Riot].ContainsContainer(othersContainer))
                wrong.Add("the prefill of another guest ended");
            Assert.True(wrong.Count == 0, $"after a ban from an older row, {when}: {string.Join("; ", wrong)}");

            await BanSurvivesANewSignInTests.LiftTheBanAsync(admin);
            foreach (SignedInHubSocket page in pages)
                AssertOpened(await OpenPrefillAsync(page));
        }
        finally
        {
            pages.ForEach(page => page.Dispose());
        }

        PrefillDaemonServiceBase NewDaemon(IServiceProvider app, PrefillPlatform service)
        {
            DaemonDeps deps = doubles.MakeDeps(
                app.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                app.GetRequiredService<PrefillSessionService>(),
                PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true),
                notifications: app.GetRequiredService<ISignalRNotificationService>());
            return PrefillContainerOrchestrationTests.BuildDaemon(
                service, deps with { StateService = app.GetRequiredService<IStateService>() }, containers[service]);
        }

        // Every container but the other guest's.
        int GuestsContainers() => containers.Values.Sum(gateway => gateway.ContainerCount)
            - (containers[PrefillPlatform.Riot].ContainsContainer(othersContainer) ? 1 : 0);
    }

    internal static string[] PrefillHubs(EndpointAuthorizationHost host)
    {
        string[] hubs = [.. PasswordChangeHubHandshakeTests.MappedHubPaths(host).Where(path => path != "/hubs/downloads")];
        Assert.Equal(Enum.GetValues<PrefillPlatform>().Length, hubs.Length);
        return hubs;
    }

    /// <summary>
    /// "Continue as guest" in this browser. The cookies of the answer come back apart from the browser's own, so an
    /// answer can be lost on its way or arrive after another one.
    /// </summary>
    private static async Task<CookieContainer> StartGuestAsync(EndpointAuthorizationHost host, CookieContainer browser)
    {
        // The page was loaded before the click, and that answer arrived.
        using (HttpClient page = NewClient(host, browser))
            await EndpointAuthorizationHost.PrimeAntiforgeryAsync(page);
        var answered = new CookieContainer();
        answered.Add(App, browser.GetCookies(App));
        using HttpClient click = NewClient(host, answered);
        await BanSurvivesANewSignInTests.SignInAsync(host, click, account: null);
        return answered;
    }

    private static HttpClient NewClient(EndpointAuthorizationHost host, CookieContainer cookies)
        => host.Application.CreateDefaultClient(App, new CookieContainerHandler(cookies));

    private static async Task<Guid> SessionIdAsync(EndpointAuthorizationHost host, CookieContainer browser)
    {
        using HttpClient page = NewClient(host, browser);
        return await AccountHolderRouteAccessTests.SessionIdAsync(page);
    }

    /// <summary>Opens a prefill on every service and returns the ones that do not answer with <paramref name="expected"/>.</summary>
    private static async Task<List<string>> OtherAnswersAsync(EndpointAuthorizationHost host, CookieContainer browser, string expected)
    {
        var others = new List<string>();
        foreach (string hub in PrefillHubs(host))
        {
            using SignedInHubSocket page = await ConnectAsync(host, hub, browser.GetCookieHeader(App));
            string answer = AnswerOf(await OpenPrefillAsync(page));
            if (answer != expected)
                others.Add($"{hub} answers {answer}");
        }
        return others;
    }

    /// <summary>Opens a live connection as the page does: it asks for the token of its session first.</summary>
    internal static async Task<SignedInHubSocket> ConnectAsync(EndpointAuthorizationHost host, string hub, string cookies)
    {
        using HttpClient page = host.Application.Server.CreateClient();
        string token = await DownloadHubCookieConnectionTests.HubTokenAsync(page, cookies);
        var socket = new SignedInHubSocket(await PasswordChangeHubHandshakeTests.OpenHubSocketAsync(host, hub, cookies, token));
        await socket.SendFrameAsync(SignedInHubSocket.HandshakeFrame, Bound);
        return socket;
    }

    /// <summary>Calls the hub method the Prefill page calls and returns its result.</summary>
    private static async Task<JsonElement> OpenPrefillAsync(SignedInHubSocket page)
    {
        await page.SendFrameAsync(
            "{\"type\":1,\"invocationId\":\"open\",\"target\":\"OpenSessionAsync\",\"arguments\":[]}\u001e", Bound);
        string? frame = await page.ReadFrameContainingAsync("\"invocationId\":\"open\"", Bound);
        Assert.True(frame is not null, "the live connection closed or never answered the prefill's start");
        using JsonDocument answer = JsonDocument.Parse(frame);
        Assert.True(answer.RootElement.TryGetProperty("result", out JsonElement result), frame);
        return result.Clone();
    }

    /// <summary>The key of the refusal, or that the prefill was opened.</summary>
    private static string AnswerOf(JsonElement result)
        => result.TryGetProperty("stageKey", out JsonElement key) && key.GetString() is { } refusal ? refusal : Opened;

    private static void AssertOpened(JsonElement result)
        => Assert.True(AnswerOf(result) == Opened, $"the prefill was not opened: {result}");
}
