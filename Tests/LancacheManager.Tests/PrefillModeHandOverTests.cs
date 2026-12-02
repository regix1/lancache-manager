using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Models;
using static LancacheManager.Tests.StateTestMethods;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam daemon image that lists `prefillMode` is handed the stored download mode and cache generation with each
/// run, and the generation with each picker cache check. An older Steam image and every other service get neither, so
/// they read the command as before; an Incremental setting on an older Steam image refuses the Start instead of
/// quietly running a Full one. A stored version that is blank proves nothing on the picker check either.
/// </summary>
public sealed class PrefillModeHandOverTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly string _root;

    public PrefillModeHandOverTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "lm-prefill-mode-hand-over-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("incremental")]
    [InlineData("full")]
    public async Task ASteamStartOnAnImageThatListsTheModeSendsTheStoredModeAndGenerationAsync(string mode)
    {
        await using var fixture = await RunFixture.CreateAsync();
        var state = await UseSteamSettingsAsync(fixture, mode, listsMode: true);

        var run = await fixture.StartAsync("10");

        var sent = fixture.Client.Pages[run.PrefillRunId].Options;
        Assert.Equal(mode, sent.Mode);
        Assert.NotNull(state.GetCacheGeneration());
        Assert.Equal(state.GetCacheGeneration(), sent.CacheGeneration);
    }

    [Fact]
    public async Task AnEpicStartSendsNeitherTheModeNorTheGenerationAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var state = await NewStateAsync("incremental");
        var epic = PrefillRunTests.NewDaemon(fixture, PrefillPlatform.Epic, services: null);
        PrefillRunTests.SetField(epic, "_stateService", state);
        var (session, client) = PrefillRunTests.AddSession<RunClient>(epic, ["prefillMode"]);

        var started = await epic.PrefillAsync(session.Id, appIds: ["fortnite"], notificationMode: "silent");

        var sent = client.Pages[started.RunId!.Value].Options;
        Assert.Null(sent.Mode);
        Assert.Null(sent.CacheGeneration);
    }

    [Fact]
    public async Task AnIncrementalStartOnASteamImageWithoutTheModeIsRefusedBeforeAnyDaemonCallAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        await UseSteamSettingsAsync(fixture, "incremental", listsMode: false);

        var refusal = await Assert.ThrowsAsync<ConflictException>(
            () => fixture.Daemon.PrefillAsync(fixture.Session.Id, appIds: ["10"], notificationMode: "silent"));

        Assert.Equal("errors.prefill.modeNeedsNewerDaemon", refusal.StageKey);
        Assert.Equal(0, fixture.Client.StartCount);
        Assert.Empty(fixture.Session.Runs);
    }

    [Fact]
    public async Task AFullStartOnASteamImageWithoutTheModeSendsNeitherAndRunsAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        await UseSteamSettingsAsync(fixture, "full", listsMode: false);

        var run = await fixture.StartAsync("10");

        var sent = fixture.Client.Pages[run.PrefillRunId].Options;
        Assert.Null(sent.Mode);
        Assert.Null(sent.CacheGeneration);
        Assert.Equal(1, fixture.Client.StartCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSteamPickerCheckSendsTheStoredGenerationOnlyToAnImageThatListsTheModeAsync(bool listsMode)
    {
        await using var fixture = await RunFixture.CreateAsync();
        var state = await UseSteamSettingsAsync(fixture, "incremental", listsMode);

        var parameters = await CaptureCacheCheckAsync(async client =>
        {
            fixture.Session.Client = client;
            await fixture.Daemon.GetCacheStatusAsync(
                fixture.Session.Id, ["20"], DateTimeOffset.UtcNow.AddMinutes(2), ["windows"]);
        });

        if (listsMode)
            Assert.Equal(state.GetCacheGeneration(), parameters.GetProperty("cacheGeneration").GetString());
        else
            Assert.False(parameters.TryGetProperty("cacheGeneration", out _));
    }

    [Fact]
    public async Task AnotherServicesPickerCheckSendsNoGenerationAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        var state = await NewStateAsync("incremental");
        var epic = PrefillRunTests.NewDaemon(fixture, PrefillPlatform.Epic, services: null);
        PrefillRunTests.SetField(epic, "_stateService", state);
        var (session, _) = PrefillRunTests.AddSession<RunClient>(epic, ["prefillMode"]);

        var parameters = await CaptureCacheCheckAsync(async client =>
        {
            session.Client = client;
            await epic.GetCacheStatusAsync(session.Id, ["fortnite"], DateTimeOffset.UtcNow.AddMinutes(2));
        });

        Assert.False(parameters.TryGetProperty("cacheGeneration", out _));
    }

    [Fact]
    public async Task ThePickerCheckSendsNoVersionForAStoredBlankVersionAsTheStartDoesAsync()
    {
        await using var fixture = await RunFixture.CreateAsync();
        await using (var context = new AppDbContext(fixture.Options))
        {
            context.PrefillCachedApps.Add(new PrefillCachedApp
            {
                Platform = PrefillPlatform.Steam,
                AppId = "20",
                CacheRevision = " ",
                CachedAtUtc = DateTime.UtcNow
            });
            await context.SaveChangesAsync();
        }

        var parameters = await CaptureCacheCheckAsync(async client =>
        {
            fixture.Session.Client = client;
            await ((TestableSteamDaemonService)fixture.Daemon).GetStringStatusAsync(
                fixture.Session.Id, ["20"], DateTimeOffset.UtcNow.AddMinutes(2));
        });

        var app = Assert.Single(JsonDocument.Parse(parameters.GetProperty("cachedApps").GetString()!).RootElement.EnumerateArray());
        Assert.Equal("20", app.GetProperty("appId").GetString());
        Assert.True(!app.TryGetProperty("revision", out var revision) || revision.ValueKind == JsonValueKind.Null,
            $"the picker check sent the stored blank version {revision} for an app the Start would download again");
    }

    private async Task<StateService> NewStateAsync(string mode)
    {
        var folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var state = CreateStateService(folder);
        state.SetDefaultPrefillMode(mode);
        await state.BumpCacheGenerationAsync();
        return state;
    }

    // The fixture's Steam daemon reads the stored settings, and its status lists the mode or not.
    internal async Task<StateService> UseSteamSettingsAsync(RunFixture fixture, string mode, bool listsMode)
    {
        var state = await NewStateAsync(mode);
        PrefillRunTests.SetField(fixture.Daemon, "_stateService", state);
        fixture.Client.ExtraFeatures = listsMode ? ["prefillMode"] : [];
        fixture.Session.Capabilities = fixture.Client.Advertised();
        return state;
    }

    /// <summary>Answers one status read and one cache check on a loopback daemon, and returns the check's parameters.</summary>
    internal static async Task<JsonElement> CaptureCacheCheckAsync(Func<IDaemonClient, Task> ask)
    {
        var status = JsonSerializer.SerializeToElement(new
        {
            isLoggedIn = true,
            isInitialized = true,
            features = new[] { "cacheStatusAppIds", "cacheStatusV2" }
        });
        // The check's answer is not under test; a refusal ends the check as an unknown status.
        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(type => type == "status"
            ? new DaemonClientConnectionLifecycleTests.Reply(true, Result: status)
            : new DaemonClientConnectionLifecycleTests.Reply(false));

        await ask(daemon.Client).WaitAsync(Bound);

        var command = daemon.Requests[1];
        Assert.Equal("check-cache-status", command.GetProperty("type").GetString());
        return command.GetProperty("parameters");
    }
}
