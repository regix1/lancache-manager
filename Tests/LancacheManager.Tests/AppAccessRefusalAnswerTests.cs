using System.Net.Sockets;
using System.Text.Json;
using LancacheManager.Core.Services.SteamPrefill;
using Microsoft.AspNetCore.Http;

namespace LancacheManager.Tests;

/// <summary>
/// A file or a daemon that refuses the app itself is not the missing right of the person who asked, so the answer is
/// not the 403 of a missing right.
/// </summary>
public sealed class AppAccessRefusalAnswerTests
{
    // The kernel lets nobody open this file for reading, root included, where a closed file mode would not stop root.
    private const string UnreadableFile = "/sys/bus/cpu/uevent";

    [Fact]
    public async Task ARefusedLoginFileNamesItsReasonAndIsReadAgainAsync()
    {
        // The refused path is a Linux kernel path.
        if (!OperatingSystem.IsLinux()) return;

        using var fixture = new IntegrationFixture();
        string path = fixture.Xbox.GetCredentialsFilePath();
        Directory.CreateDirectory(fixture.Xbox.GetAuthDirectory());
        File.CreateSymbolicLink(path, UnreadableFile);

        // The status request and every sign-in and sign-out ask this first.
        Exception? thrown = Record.Exception(() => fixture.Xbox.GetIntegrationAccess(fixture.Owner));
        Assert.NotNull(thrown);
        ErrorStageKeyResponseTests.Refusal refusal = await ErrorStageKeyResponseTests.RunMiddlewareAsync(thrown);
        Assert.Equal(
            (StatusCodes.Status503ServiceUnavailable, "errors.integration.loginFileUnreadable"),
            (refusal.StatusCode, refusal.StageKey));

        File.Delete(path);
        Assert.True(fixture.Xbox.GetIntegrationAccess(fixture.Owner).CanManage);
    }

    [Fact]
    public async Task ADaemonThatRefusesTheSharedSecretIsNotAnsweredAsAMissingRightAsync()
    {
        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var endpoint = DaemonClientConnectionLifecycleTests.LoopbackEndpoint.Create(useTcp: true);
        using IDaemonClient client = endpoint.CreateClient(sharedSecret: "outdated");

        Task connecting = client.ConnectAsync(timeout.Token);
        using Socket connection = await endpoint.AcceptAsync(timeout.Token);
        using var stream = new NetworkStream(connection, ownsSocket: false);
        JsonElement request = await DaemonClientConnectionLifecycleTests.ReadRequestWithBodyAsync(stream, timeout.Token);
        Assert.Equal("auth", request.GetProperty("type").GetString());
        await DaemonClientConnectionLifecycleTests.WriteResponseAsync(
            stream, request.GetProperty("id").GetString()!, success: false, message: null, error: "Invalid secret", timeout.Token);

        Exception? thrown = await Record.ExceptionAsync(() => connecting);
        Assert.NotNull(thrown);
        Assert.Contains("Invalid secret", thrown.Message, StringComparison.Ordinal);
        ErrorStageKeyResponseTests.Refusal refusal = await ErrorStageKeyResponseTests.RunMiddlewareAsync(thrown);
        Assert.Equal(
            (StatusCodes.Status500InternalServerError, "errors.http.unexpected"),
            (refusal.StatusCode, refusal.StageKey));
    }
}
