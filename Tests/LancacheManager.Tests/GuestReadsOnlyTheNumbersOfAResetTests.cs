using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A database reset tells every browser how far it is. A guest's browser gets what the progress texts put into their
/// sentence, the numbers and the name of the cleared table, and nothing of what the reset did to the saved game logins
/// or why it failed.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GuestReadsOnlyTheNumbersOfAResetTests
{
    private const string Logins = "persistentLoginFailures";
    private const string Service = "BattleNet";
    private const string Reason = "could not open the login folder of the owner";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AGuestGetsTheNumbersOfAResetAndNothingAboutLoginsAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        using HttpClient guestClient = await host.CreateGuestClientAsync();
        using IServiceScope scope = host.Application.Services.CreateScope();
        (string userCookie, _) = await DownloadHubCookieConnectionTests.SessionAsync(host, scope, SessionType.User);
        using SignedInHubSocket guest = await ConnectAsync(host, guestClient.DefaultRequestHeaders.GetValues("Cookie").Single());
        using SignedInHubSocket user = await ConnectAsync(host, userCookie);
        ISignalRNotificationService notifications = host.Application.Services.GetRequiredService<ISignalRNotificationService>();

        // Every progress text of a reset with the values it shows, and the two endings, which show none.
        List<(string StageKey, OperationStatus Status, Dictionary<string, object?> Shown)> reports =
        [
            .. RecoveryProgressContextContractTests.ActiveStages
                .Select(stage => ((string)stage[0], OperationStatus.Running, (Dictionary<string, object?>)stage[1]))
                .Where(stage => stage.Item1.StartsWith("signalr.dbReset.", StringComparison.Ordinal))
        ];
        Assert.NotEmpty(reports);
        reports.Add(("signalr.dbReset.complete", OperationStatus.Completed, []));
        reports.Add(("signalr.dbReset.failed", OperationStatus.Failed, []));

        var wrong = new List<string>();
        foreach ((string stageKey, OperationStatus status, Dictionary<string, object?> shown) in reports)
        {
            Guid operation = Guid.NewGuid();
            await notifications.NotifyAllAsync(SignalREvents.DatabaseResetProgress, new DatabaseResetProgress(
                operation, status == OperationStatus.Running, 50, status, stageKey, $"Prefill login still active for: {Service}",
                TablesCleared: 1, TotalTables: 2, FilesDeleted: 0, DateTime.UtcNow,
                new Dictionary<string, object?>(shown) { [Logins] = new[] { Service }, ["errorDetail"] = Reason }));

            string received = await ReportAsync(guest, operation);
            Dictionary<string, string> context = ContextOf(received);
            foreach ((string key, object? value) in shown)
            {
                if (!context.TryGetValue(key, out string? sent) || sent != JsonSerializer.Serialize(value))
                    wrong.Add($"{stageKey} no longer brings {key}, which its text shows");
            }
            List<string> more = [.. context.Keys.Except(shown.Keys)];
            if (more.Count > 0)
                wrong.Add($"{stageKey} brings {string.Join(", ", more)}");
            else if (received.Contains(Service, StringComparison.Ordinal) || received.Contains(Reason, StringComparison.Ordinal))
                wrong.Add($"{stageKey} names a game login or the reason of a failure");

            // The Data page of an account names the services whose login is still active.
            if (!ContextOf(await ReportAsync(user, operation)).ContainsKey(Logins))
                wrong.Add($"{stageKey} no longer tells an account which logins are still active");
        }

        Assert.True(wrong.Count == 0, "a guest's browser during a database reset: " + string.Join("; ", wrong));
    }

    internal static async Task<SignedInHubSocket> ConnectAsync(EndpointAuthorizationHost host, string cookie)
    {
        SignedInHubSocket socket = await BannedGuestStaysBannedInTheBrowserTests.ConnectAsync(host, "/hubs/downloads", cookie);
        // The hub joins the groups first and seeds the caller last.
        Assert.True(await socket.ReadUntilAsync(SignalREvents.ActivityUpdated, Bound), "the hub never seeded the connection");
        return socket;
    }

    private static async Task<string> ReportAsync(SignedInHubSocket page, Guid operation)
    {
        string? frame = await page.ReadFrameContainingAsync(operation.ToString(), Bound);
        Assert.True(frame is not null, "a page no longer hears how far the reset is");
        return frame;
    }

    /// <summary>The values of the report, each as the JSON text the page gets.</summary>
    private static Dictionary<string, string> ContextOf(string frame)
    {
        using JsonDocument message = JsonDocument.Parse(frame);
        return message.RootElement.GetProperty("arguments")[0].GetProperty("context").EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value.GetRawText());
    }
}
