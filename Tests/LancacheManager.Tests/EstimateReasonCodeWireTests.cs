using System.Net.Sockets;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

/// <summary>
/// The daemon's typed reason an app has no size estimate reaches the browser unchanged, so the picker words it from the
/// code rather than from the daemon's English sentence.
/// </summary>
public sealed class EstimateReasonCodeWireTests
{
    [Fact]
    public async Task EstimateAnswerKeepsTheUnavailableReasonCodeAsync()
    {
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(true);
        using var client = endpoint.CreateClient();
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var daemon = Task.Run(async () =>
        {
            using var connection = await endpoint.AcceptAsync(timeout.Token);
            using var stream = new NetworkStream(connection, ownsSocket: false);
            var request = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream, timeout.Token);
            Assert.Equal("get-selected-apps-status", request.GetProperty("type").GetString());
            await DaemonClientConnectionLifecycleTests.WriteResponseAsync(stream, request.GetProperty("id").GetString()!,
                true, null, null, timeout.Token, result: JsonSerializer.SerializeToElement(new
                {
                    apps = new[]
                    {
                        new
                        {
                            appId = "10",
                            name = "Game",
                            downloadSize = 0,
                            isUpToDate = false,
                            isUnsupportedOs = false,
                            unavailableReason = "The app has no depots for the chosen systems.",
                            unavailableReasonCode = "no-depots"
                        }
                    },
                    totalDownloadSize = 0
                }));
        }, timeout.Token);

        SelectedAppsStatus estimate = await client.GetSelectedAppsStatusAsync(["windows"], [], [], languages: null, timeout.Token);
        await daemon;

        // The hub hands this same object to the browser, so its serialized form is the browser's answer.
        using var browserAnswer = JsonDocument.Parse(JsonSerializer.Serialize(estimate));
        var app = Assert.Single(browserAnswer.RootElement.GetProperty("apps").EnumerateArray());
        Assert.True(app.TryGetProperty("unavailableReasonCode", out var code),
            "The estimate answer dropped the daemon's unavailableReasonCode.");
        Assert.Equal("no-depots", code.GetString());
        Assert.Equal("The app has no depots for the chosen systems.", app.GetProperty("unavailableReason").GetString());
    }
}
