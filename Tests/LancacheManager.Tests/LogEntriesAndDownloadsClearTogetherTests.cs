using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A download and the log entries it was built from are one record. With only the log entries gone, reading the logs
/// again adds the bytes of every line to its download a second time; with only the downloads gone, every line is
/// already known and no download is built. So a request that clears one of the two clears both, says so in its answer,
/// and starts the next read of the logs from the first line.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class LogEntriesAndDownloadsClearTogetherTests
{
    [Theory]
    [InlineData("LogEntries")]
    [InlineData("Downloads")]
    [InlineData("LogEntries", "Downloads")]
    public async Task ClearingOneOfTheTwoClearsBothAndSaysSoAsync(params string[] asked)
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient admin = await host.CreateAdminClientAsync();
        IDbContextFactory<AppDbContext> contexts = host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await DatabaseResetPrefillSessionsHttpTests.SeedLinkedRowsAsync(contexts);
        StateService state = host.Application.Services.GetRequiredService<StateService>();
        state.SetLogPosition("default", 500);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/database/tables")
        {
            Content = JsonContent.Create(new { tables = asked })
        };

        using HttpResponseMessage response = await admin.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using JsonDocument answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        OperationInfo reset = await DatabaseResetPrefillSessionsHttpTests.WaitForOperationAsync(
            host, answer.RootElement.GetProperty("operationId").GetGuid());
        Assert.Equal(OperationStatus.Completed, reset.Status);
        string[] answered = [.. answer.RootElement.GetProperty("tables").EnumerateArray().Select(table => table.GetString()!).Order()];
        await using AppDbContext read = await contexts.CreateDbContextAsync();
        int logEntries = await read.LogEntries.CountAsync();
        int downloads = await read.Downloads.CountAsync();
        long position = state.GetLogPosition("default");
        Assert.True(
            logEntries == 0 && downloads == 0 && position == 0 && answered is ["Downloads", "LogEntries"],
            $"A request to clear {string.Join(" and ", asked)} left {logEntries} log entries, {downloads} downloads and the "
            + $"next read at line {position}, and its answer names {string.Join(" and ", answered)}");
        // The reset clears the pair, not everything that points at it.
        Assert.True(await read.Events.AnyAsync());
        Assert.True(await read.CachedCorruptionScans.AnyAsync());
    }

    [Fact]
    public async Task RequestsForEitherOrBothAreTheSameWaitingResetAsync()
    {
        var (tracker, queue) = OperationWaitlistRequestKeyTests.CreateQueue();
        // The reset is never started: the clear stays in the way until the test ends.
        var controller = new DatabaseController(null!, NullLogger<DatabaseController>.Instance, queue);
        using var clearing = new CancellationTokenSource();
        Guid blocker = tracker.RegisterOperation(OperationType.CacheClearing, "Cache Clear (All)", clearing);

        foreach (List<string> tables in new List<string>[] { ["LogEntries"], ["Downloads"], ["Downloads", "LogEntries"], ["Events"] })
        {
            IActionResult answer = await controller.ResetSelectedTablesAsync(new ResetTablesRequest { Tables = tables });
            Assert.IsType<AcceptedResult>(answer);
        }

        int waiting = tracker.GetWaitingOperations().Count(operation => operation.Type == OperationType.DatabaseReset);
        foreach (OperationInfo operation in tracker.GetWaitingOperations().ToList()) tracker.CancelOperation(operation.Id);
        tracker.CompleteOperation(blocker, success: true);
        Assert.True(waiting == 2,
            $"Log Entries, Downloads and both are the same work, and Events is another: 2 cards should wait, and {waiting} do");
    }
}
