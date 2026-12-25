using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// A Top prefill must reach every daemon that offers Top. Steam reads the count from `top`; the Xbox and
/// Epic daemons read `selection=top` and the count from `topCount`, and treat `top` as true/false. The Steam
/// download mode and the cache generation travel beside them only when the run carries them.
/// </summary>
public sealed class TopSelectionWireTests
{
    [Fact]
    public async Task TopPrefillNamesTheSelectionAndTheCountForEveryDaemonAsync()
    {
        var parameters = await CapturePrefillParametersAsync(new DaemonRunOptions
        {
            Selection = "top",
            TopCount = 50,
            MaxConcurrency = 1
        });

        Assert.True(parameters.TryGetProperty("top", out var steamCount) && steamCount.GetString() == "50",
            "The Steam daemon no longer receives its count in `top`.");
        Assert.True(parameters.TryGetProperty("selection", out var selection) && selection.GetString() == "top",
            "The prefill command has no `selection=top`, so the Xbox and Epic daemons read an empty explicit "
            + "selection and refuse the Top run (\"Explicit selection is empty\").");
        Assert.True(parameters.TryGetProperty("topCount", out var count) && count.GetString() == "50",
            "The prefill command has no `topCount=50`, so the Xbox and Epic daemons never see the requested count.");
        // A run without a mode or a generation sends neither, so a daemon that predates them reads the command as before.
        Assert.False(parameters.TryGetProperty("mode", out _));
        Assert.False(parameters.TryGetProperty("cacheGeneration", out _));
    }

    [Fact]
    public async Task PrefillCarriesTheModeAndTheCacheGenerationWhenTheRunHasThemAsync()
    {
        var parameters = await CapturePrefillParametersAsync(new DaemonRunOptions
        {
            Selection = "selected",
            AppIds = ["10"],
            MaxConcurrency = 1,
            Mode = "incremental",
            CacheGeneration = "g2"
        });

        Assert.Equal("incremental", parameters.GetProperty("mode").GetString());
        Assert.Equal("g2", parameters.GetProperty("cacheGeneration").GetString());
    }

    [Theory]
    [InlineData(1_048_576L)]
    [InlineData(null)]
    public async Task PrefillCarriesThePieceSizeOnlyWhenTheRunHasOneAsync(long? pieceBytes)
    {
        var parameters = await CapturePrefillParametersAsync(new DaemonRunOptions
        {
            Selection = "selected",
            AppIds = ["teamfighttactics"],
            MaxConcurrency = 1,
            PieceBytes = pieceBytes
        });

        // The Riot daemon asks for whole bundles when the command names no size.
        Assert.Equal(pieceBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            parameters.TryGetProperty("pieceBytes", out var sent) ? sent.GetString() : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrefillCarriesTheLanguagesOnlyWhenTheRunHasThemAsync(bool hasLanguages)
    {
        JsonElement parameters = await CapturePrefillParametersAsync(new DaemonRunOptions
        {
            Selection = "selected",
            AppIds = ["valorant"],
            MaxConcurrency = 1,
            Languages = hasLanguages ? ["en", "de_DE"] : null
        });

        // The Riot daemon reads a JSON array and refuses a comma list; without the parameter it downloads English.
        Assert.Equal(hasLanguages ? "[\"en\",\"de_DE\"]" : null,
            parameters.TryGetProperty("languages", out JsonElement sent) ? sent.GetString() : null);
    }

    [Theory]
    [InlineData("g3")]
    [InlineData(null)]
    public async Task CacheStatusCarriesTheCacheGenerationOnlyWhenGivenAsync(string? cacheGeneration)
    {
        var parameters = await PrefillModeHandOverTests.CaptureCacheCheckAsync(client =>
            ((DaemonClientBase)client).CheckCacheStatusAsync(
                [20u],
                [],
                [new CacheAppScope { AppId = 20, Authority = CacheAuthority.Empty }],
                DateTimeOffset.UtcNow.AddMinutes(2),
                ["windows"],
                cacheGeneration: cacheGeneration));

        Assert.Equal("2", parameters.GetProperty("cacheStatusVersion").GetString());
        if (cacheGeneration is null)
            Assert.False(parameters.TryGetProperty("cacheGeneration", out _));
        else
            Assert.Equal(cacheGeneration, parameters.GetProperty("cacheGeneration").GetString());
    }

    /// <summary>Starts one prefill with <paramref name="options"/> on a loopback daemon and returns the parameters it sent.</summary>
    private static async Task<JsonElement> CapturePrefillParametersAsync(DaemonRunOptions options)
    {
        var runId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();
        var capabilities = JsonSerializer.SerializeToElement(RunClient.Capabilities(instanceId), JsonSerializerOptions.Web);
        var started = JsonSerializer.SerializeToElement(new
        {
            success = true,
            runId,
            daemonInstanceId = instanceId,
            state = "started"
        });
        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(type => type == "status"
            ? new DaemonClientConnectionLifecycleTests.Reply(true, Result: capabilities)
            : new DaemonClientConnectionLifecycleTests.Reply(true, Result: started));
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        Assert.True((await daemon.Client.GetStatusAsync(timeout.Token))?.SupportsConcurrentPrefill);
        Assert.True((await daemon.Client.PrefillAsync(runId, instanceId, options, cancellationToken: timeout.Token)).Success);

        var command = daemon.Requests[1];
        Assert.Equal("prefill", command.GetProperty("type").GetString());
        return command.GetProperty("parameters");
    }

    [Fact]
    public async Task DaemonClientTranslatesOldItemWordsAcrossWireEndpointsAsync()
    {
        var runId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var oldItem = new DaemonRunItem
        {
            AppId = "10",
            Name = "Alpha",
            State = "pending",
            Result = "success",
            Sequence = 2
        };
        var newItem = new DaemonRunItem
        {
            AppId = "20",
            Name = "Bravo",
            State = "queued",
            Result = "completed",
            Sequence = 3
        };
        var activeSnapshot = new DaemonRunSnapshot
        {
            OperationId = runId.ToString(),
            DaemonInstanceId = instanceId,
            Sequence = 2,
            StartedAt = now,
            UpdatedAt = now,
            State = "downloading",
            CurrentItem = oldItem,
            TotalApps = 2
        };
        var recentSnapshot = activeSnapshot with
        {
            OperationId = Guid.NewGuid().ToString(),
            State = "completed",
            CurrentItem = oldItem with { AppId = "30" }
        };
        var capabilities = RunClient.Capabilities(instanceId);
        capabilities.ActiveOperations = [activeSnapshot];
        capabilities.RecentOperations = [recentSnapshot];
        var statusJson = JsonSerializer.SerializeToElement(capabilities, JsonSerializerOptions.Web);
        var pageJson = JsonSerializer.SerializeToElement(
            new DaemonOperationPage(activeSnapshot, new DaemonRunOptions { AppIds = ["10", "20"], MaxConcurrency = 1 },
                true, 2, [oldItem, newItem], null),
            JsonSerializerOptions.Web);
        var cancelJson = JsonSerializer.SerializeToElement(
            activeSnapshot with { State = "canceling" },
            JsonSerializerOptions.Web);

        using var daemon = new DaemonClientConnectionLifecycleTests.ScriptedDaemon(type => type switch
        {
            "status" => new DaemonClientConnectionLifecycleTests.Reply(true, Result: statusJson),
            "get-operation" => new DaemonClientConnectionLifecycleTests.Reply(true, Result: pageJson),
            "cancel-prefill" => new DaemonClientConnectionLifecycleTests.Reply(true, Result: cancelJson),
            _ => new DaemonClientConnectionLifecycleTests.Reply(false, ErrorCode: "unexpected")
        });
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        var status = await daemon.Client.GetStatusAsync(timeout.Token);
        Assert.NotNull(status);
        var active = Assert.Single(status.ActiveOperations!);
        Assert.Equal("queued", active.CurrentItem!.State);
        Assert.Equal("completed", active.CurrentItem.Result);
        var recent = Assert.Single(status.RecentOperations!);
        Assert.Equal("queued", recent.CurrentItem!.State);
        Assert.Equal("completed", recent.CurrentItem.Result);

        var page = await daemon.Client.GetOperationAsync(runId, instanceId, cancellationToken: timeout.Token);
        Assert.Equal("queued", page.Operation.CurrentItem!.State);
        Assert.Equal("completed", page.Operation.CurrentItem.Result);
        Assert.All(page.Items, item =>
        {
            Assert.Equal("queued", item.State);
            Assert.Equal("completed", item.Result);
        });

        var canceled = await daemon.Client.CancelPrefillAsync(runId, instanceId, timeout.Token);
        Assert.Equal("queued", canceled.CurrentItem!.State);
        Assert.Equal("completed", canceled.CurrentItem.Result);
    }
}
