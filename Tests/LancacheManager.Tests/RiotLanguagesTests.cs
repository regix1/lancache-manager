using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// The languages an admin stores for Riot, and the three commands that hand them to the Riot daemon: the start of a run,
/// the cache check and the size. Every other service sends what it sent before there was a language choice.
/// </summary>
public sealed class RiotLanguagesTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lm-riot-languages-" + Guid.NewGuid().ToString("N"));

    public RiotLanguagesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AnInstallThatNeverSavedAChoiceAnswersEnglish()
    {
        (SystemController controller, _) = DefaultGuestPreferencesTests.CreateController<RecordingNotifications>(CreateStateService(_root));

        Assert.Equal(["en"], Read(controller).Languages);
    }

    [Theory]
    [InlineData("en,de_DE", "en,de_DE")]
    [InlineData("de_DE,all,en", "all")]
    [InlineData("fr_FR,en,fr_FR", "fr_FR,en")]
    public async Task ASavedListIsAnsweredAnnouncedAndThereAfterARestartAsync(string picked, string stored)
    {
        string[] expected = stored.Split(',');
        (SystemController controller, RecordingNotifications notifications) =
            DefaultGuestPreferencesTests.CreateController<RecordingNotifications>(CreateStateService(_root));

        ActionResult<PrefillDefaultsResponse> result = await controller.SetPrefillDefaultsAsync(
            new SetPrefillDefaultsRequest { Languages = [.. picked.Split(',')] });

        PrefillDefaultsResponse saved = Assert.IsType<PrefillDefaultsResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(expected, saved.Languages);
        Assert.Equal(expected, Read(controller).Languages);
        // The save starts its push before it answers, so the list is complete here.
        (string method, string eventName, object? announced) = Assert.Single(notifications.Events);
        Assert.Equal(SignalREvents.PrefillDefaultsChanged, eventName);
        Assert.Equal(nameof(ISignalRNotificationService.NotifyAllAsync), method);
        Assert.Equal(expected, DefaultGuestPreferencesTests.ReadPayload<List<string>>(announced, "languages"));
        Assert.Equal(expected, CreateStateService(_root).GetDefaultPrefillLanguages());
    }

    [Theory]
    [InlineData("")]
    [InlineData("en,xx_XX")]
    [InlineData("EN")]
    [InlineData("all,xx_XX")]
    public async Task AnEmptyListAndAnUnknownValueAreRefusedByKeyAndChangeNothingAsync(string picked)
    {
        StateService state = CreateStateService(_root);
        state.SetDefaultPrefillLanguages(["de_DE"]);
        (SystemController controller, RecordingNotifications notifications) =
            DefaultGuestPreferencesTests.CreateController<RecordingNotifications>(state);

        ValidationException refusal = await Assert.ThrowsAsync<ValidationException>(() => controller.SetPrefillDefaultsAsync(
            new SetPrefillDefaultsRequest
            {
                Languages = [.. picked.Split(',', StringSplitOptions.RemoveEmptyEntries)],
                OperatingSystems = ["linux"],
                MaxConcurrency = "4",
                Mode = "incremental"
            }));

        Assert.Equal("errors.prefill.languagesUnknown", refusal.StageKey);
        Assert.Equal(["de_DE"], state.GetDefaultPrefillLanguages());
        Assert.Equal(["windows", "linux", "macos"], state.GetDefaultPrefillOperatingSystems());
        Assert.Equal("auto", state.GetDefaultPrefillMaxConcurrency());
        Assert.Equal("full", state.GetDefaultPrefillMode());
        Assert.Empty(notifications.Events);
    }

    [Fact]
    public async Task ASaveWithoutLanguagesLeavesTheStoredOnesAsync()
    {
        StateService state = CreateStateService(_root);
        state.SetDefaultPrefillLanguages(["de_DE"]);
        (SystemController controller, _) = DefaultGuestPreferencesTests.CreateController<RecordingNotifications>(state);

        await controller.SetPrefillDefaultsAsync(new SetPrefillDefaultsRequest { MaxConcurrency = "4" });

        Assert.Equal(["de_DE"], state.GetDefaultPrefillLanguages());
        Assert.Equal("4", state.GetDefaultPrefillMaxConcurrency());
    }

    [Theory]
    [InlineData(null, "en")]
    [InlineData("null", "en")]
    [InlineData("[]", "en")]
    [InlineData("[\"xx_XX\"]", "en")]
    [InlineData("[\"xx_XX\",\"de_DE\",\"de_DE\"]", "de_DE")]
    public void AStoredListLoadsWithKnownValuesOnly(string? storedJson, string expected)
    {
        CreateStateService(_root).SetDefaultPrefillLanguages(["fr_FR"]);
        string file = Directory.GetFiles(_root, "state.json", SearchOption.AllDirectories).Single();
        JsonObject written = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.True(written.Remove("DefaultPrefillLanguages"), "The state file no longer names the languages, so this case proves nothing.");
        if (storedJson is not null)
        {
            written["DefaultPrefillLanguages"] = JsonNode.Parse(storedJson);
        }
        File.WriteAllText(file, written.ToJsonString());

        Assert.Equal([expected], CreateStateService(_root).GetDefaultPrefillLanguages());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARiotStartFromThePageOrInTheAlwaysOnContainerHoldsTheStoredLanguagesAsync(bool alwaysOn)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(persistent: alwaysOn);
        PrefillDaemonServiceBase riot = RiotWithLanguages(fixture, "en", "de_DE");

        PrefillResult started = await riot.PrefillAsync(fixture.Session.Id, appIds: ["valorant"], notificationMode: "silent");

        Assert.Equal(alwaysOn, fixture.Session.IsPersistent);
        Assert.Equal(["en", "de_DE"], fixture.Client.Pages[started.RunId!.Value].Options.Languages);
        await using AppDbContext context = new(fixture.Options);
        PrefillRun row = await context.PrefillRuns.SingleAsync();
        Assert.Equal(["en", "de_DE"], JsonSerializer.Deserialize<DaemonRunOptions>(row.OptionsJson)!.Languages);
    }

    [Fact]
    public async Task AScheduledRiotRunHoldsTheStoredLanguagesAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(persistent: true);
        PrefillDaemonServiceBase riot = RiotWithLanguages(fixture, "en", "de_DE");
        using ServiceProvider services = new ServiceCollection().AddSingleton((RiotDaemonService)riot).BuildServiceProvider();
        using ScheduledPrefillService scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(services);
        ScheduledPrefillServiceRun run = ScheduledPrefillRecoveryTests.MakeRun("valorant", platform: PrefillPlatform.Riot);

        Task<ScheduledPrefillServiceRunResult> ending = (Task<ScheduledPrefillServiceRunResult>)typeof(ScheduledPrefillService)
            .GetMethod("RunServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scheduler, [run, services, DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                ScheduledPrefillConfigFactory.CreateDefault(), null])!;
        await riot.RefreshRunsAsync(fixture.Session.Id);

        Assert.Equal(["en", "de_DE"], fixture.Client.Pages[run.OperationId].Options.Languages);
        fixture.Client.Set(riot.GetRun(fixture.Session.Id, run.OperationId)!, "completed", 100, "completed");
        await riot.RefreshRunsAsync(fixture.Session.Id);
        Assert.Equal(ScheduledPrefillServiceRunResult.Ran, await ending.WaitAsync(Bound));
    }

    [Fact]
    public async Task TheRiotCacheCheckSendsTheStoredLanguagesAsAJsonArrayAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        PrefillDaemonServiceBase riot = RiotWithLanguages(fixture, "en", "de_DE");

        JsonElement parameters = await PrefillModeHandOverTests.CaptureCacheCheckAsync(async client =>
        {
            fixture.Session.Client = client;
            await riot.GetCacheStatusAsync(fixture.Session.Id, ["valorant"], DateTimeOffset.UtcNow.AddMinutes(2));
        });

        Assert.Equal("[\"en\",\"de_DE\"]", parameters.GetProperty("languages").GetString());
    }

    [Theory]
    [InlineData(PrefillPlatform.Riot, "[\"en\",\"de_DE\"]")]
    [InlineData(PrefillPlatform.BattleNet, null)]
    public async Task TheSizeSendsTheStoredLanguagesAsAJsonArrayForRiotOnlyAsync(PrefillPlatform platform, string? expected)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        PrefillDaemonServiceBase service = WithLanguages(fixture, platform, "en", "de_DE");
        JsonElement empty = JsonSerializer.SerializeToElement(new SelectedAppsStatus());
        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(
            _ => new DaemonClientConnectionLifecycleTests.Reply(true, Result: empty));
        fixture.Session.Client = daemon.Client;

        await service.GetSelectedAppsStatusAsync(fixture.Session.Id).WaitAsync(Bound);

        JsonElement command = Assert.Single(daemon.Requests);
        Assert.Equal("get-selected-apps-status", command.GetProperty("type").GetString());
        Assert.Equal(expected, command.GetProperty("parameters").TryGetProperty("languages", out JsonElement sent) ? sent.GetString() : null);
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    [InlineData(PrefillPlatform.BattleNet)]
    public async Task AnotherServiceSendsNoLanguagesAsync(PrefillPlatform platform)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        PrefillDaemonServiceBase service = WithLanguages(fixture, platform, "en", "de_DE");

        PrefillResult started = await service.PrefillAsync(fixture.Session.Id, appIds: ["game"], notificationMode: "silent");
        await service.GetSelectedAppsStatusAsync(fixture.Session.Id);

        Assert.Null(fixture.Client.Pages[started.RunId!.Value].Options.Languages);
        Assert.Null(fixture.Client.StatusLanguages);
        JsonElement parameters = await PrefillModeHandOverTests.CaptureCacheCheckAsync(async client =>
        {
            fixture.Session.Client = client;
            await service.GetCacheStatusAsync(fixture.Session.Id, ["game"], DateTimeOffset.UtcNow.AddMinutes(2));
        });
        Assert.False(parameters.TryGetProperty("languages", out _));
    }

    [Fact]
    public async Task ASteamRunAndItsSizeCarryNoLanguagesAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync();
        StateService state = CreateStateService(_root);
        state.SetDefaultPrefillLanguages(["en", "de_DE"]);
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);

        DaemonRun run = await fixture.StartAsync("10");
        await fixture.Daemon.GetSelectedAppsStatusAsync(fixture.Session.Id);

        Assert.Null(fixture.Client.Pages[run.PrefillRunId].Options.Languages);
        Assert.Null(fixture.Client.StatusLanguages);
    }

    [Theory]
    [InlineData(PrefillPlatform.Riot, false, true)]
    [InlineData(PrefillPlatform.Riot, true, true)]
    [InlineData(PrefillPlatform.Epic, false, true)]
    [InlineData(PrefillPlatform.Epic, true, false)]
    public async Task AStoredVersionOf512CharactersIsSentBackUnchangedAndUnderForceForRiotOnlyAsync(PrefillPlatform platform,
        bool force, bool sent)
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(relational: true);
        PrefillDaemonServiceBase service = WithLanguages(fixture, platform, "en");
        const string manifest = "02E01938AE89B069.manifest|";
        string version = manifest + new string('a', 512 - manifest.Length);
        var cache = new PrefillCacheService(new TestDbContextFactory(fixture.Options), NullLogger<PrefillCacheService>.Instance);
        await cache.RecordCachedAppAsync(platform, "game", "Game", 1, cachedBy: null, version);

        PrefillResult started = await service.PrefillAsync(fixture.Session.Id, appIds: ["game"], force: force, notificationMode: "silent");

        DaemonRunOptions options = fixture.Client.Pages[started.RunId!.Value].Options;
        Assert.Equal(force, options.Force);
        if (sent)
            Assert.Equal(new CachedAppInput { AppId = "game", Revision = version }, Assert.Single(options.CachedApps));
        else
            Assert.Empty(options.CachedApps);
    }

    [Fact]
    public async Task AContainerThatIgnoresTheLanguagesEndsTheRunAsBeforeAsync()
    {
        await using RunFixture fixture = await RunFixture.CreateAsync(relational: true);
        PrefillDaemonServiceBase riot = RiotWithLanguages(fixture, "de_DE");
        PrefillResult started = await riot.PrefillAsync(fixture.Session.Id, appIds: ["valorant"], notificationMode: "silent");
        DaemonRun run = riot.GetRun(fixture.Session.Id, started.RunId!.Value)!;
        // An older container reads the options without the field, so its answer names no languages.
        DaemonOperationPage page = fixture.Client.Pages[run.PrefillRunId];
        fixture.Client.Pages[run.PrefillRunId] = page with { Options = page.Options with { Languages = null } };
        fixture.Client.Set(run, "completed", 100, "completed", "02E01938AE89B069.manifest");

        await PrefillRunTests.RefreshAsync(riot, fixture.Session);

        Assert.Equal("completed", (await run.Completion.Task.WaitAsync(Bound)).Snapshot.State);
        await using AppDbContext context = new(fixture.Options);
        Assert.Equal("02E01938AE89B069.manifest", (await context.PrefillCachedApps.SingleAsync()).CacheRevision);
    }

    [Fact]
    public void ARunStoredWithoutTheFieldNamesNoLanguages()
    {
        DaemonRunOptions stored = JsonSerializer.Deserialize<DaemonRunOptions>("""{"AppIds":["valorant"],"PieceBytes":1048576}""")!;

        Assert.Null(stored.Languages);
    }

    private PrefillDaemonServiceBase RiotWithLanguages(RunFixture fixture, params string[] languages)
        => WithLanguages(fixture, PrefillPlatform.Riot, languages);

    // The fixture's session and client, on a service of the given platform that reads the stored languages.
    private PrefillDaemonServiceBase WithLanguages(RunFixture fixture, PrefillPlatform platform, params string[] languages)
    {
        StateService state = CreateStateService(_root);
        state.SetDefaultPrefillLanguages([.. languages]);
        PrefillDaemonServiceBase daemon = PrefillRunTests.NewDaemon(fixture, platform, services: null);
        PrefillRunTests.SetField(daemon, "_stateService", state);
        PrefillRunTests.InjectSession(daemon, fixture.Session);
        return daemon;
    }

    private static PrefillDefaultsResponse Read(SystemController controller)
        => Assert.IsType<PrefillDefaultsResponse>(Assert.IsType<OkObjectResult>(controller.GetPrefillDefaults(null).Result).Value);
}
