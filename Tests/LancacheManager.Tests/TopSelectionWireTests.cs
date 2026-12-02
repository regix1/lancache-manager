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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        Assert.True((await daemon.Client.GetStatusAsync(timeout.Token))?.SupportsConcurrentPrefill);
        Assert.True((await daemon.Client.PrefillAsync(runId, instanceId, options, cancellationToken: timeout.Token)).Success);

        var command = daemon.Requests[1];
        Assert.Equal("prefill", command.GetProperty("type").GetString());
        return command.GetProperty("parameters");
    }
}
