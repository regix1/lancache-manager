using System.Runtime.Versioning;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Log Removal card reads each datasource's service counts. A datasource whose count could not be
/// read (the count child failed) is not an empty log: its answer must differ from the answer for a log
/// the count read and found empty, so the card can show the failure instead of "0 entries". The stand-in
/// log manager is a shell script; the shipped image is Linux. A count that left out one log it could not
/// read shows the services it counted and names that log.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class UnreadLogCountAnswerTests
{
    [LinuxFact]
    public async Task ACountThatCouldNotBeReadDoesNotAnswerAsAnEmptyLogAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        // The path resolver stand-in names the log manager binary after the method that resolves it.
        var child = Path.Combine(
            Path.GetDirectoryName(fixture.AlphaLogPath)!,
            nameof(IPathResolver.GetRustLogManagerPath));

        // The count child fails, as one stopped by the silence limit or one that crashed does.
        WriteChild(child, "echo 'count failed' >&2\nexit 1\n");
        var failed = Answer(await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));

        // The count child reads the same logs and finds no service lines.
        WriteChild(child, "printf '%s' '{\"service_counts\":{}}' > \"$3\"\nexit 0\n");
        var empty = Answer(await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));

        Assert.True(
            failed != empty,
            "a datasource whose log count could not be read answers exactly as a log with no entries ("
            + failed + "), so the Log Removal card shows \"0 entries\" and \"No services with log entries\" with no error");
    }

    [Fact]
    public async Task ACountThatLeftOutALogNamesItPerDatasourceAndGivesNoTotalAsync()
    {
        using var fixture = new LogsControllerRustFileOperationsTests.ControllerFixture();
        fixture.CreateLogManagerBinary();
        fixture.RustHelper.TrackedProgressEventHandler = async (launch, cancellationToken) =>
        {
            // The count leaves the field out when it read every log.
            string unread = launch.ArgumentList[1] == fixture.AlphaLogPath
                ? ",\"unreadable_sources\":[\"blizzard-access.log.1\",\"steam-access.log\"]"
                : string.Empty;
            await File.WriteAllTextAsync(
                launch.ArgumentList[2], "{\"service_counts\":{\"steam\":3}" + unread + "}", cancellationToken);
            return new ProcessExecutionResult { ExitCode = 0 };
        };

        string answer = Answer(await fixture.Controller.GetServiceCountsByDatasourceAsync(CancellationToken.None));

        using JsonDocument rows = JsonDocument.Parse(answer[answer.IndexOf('[')..]);
        string[] shown = rows.RootElement.EnumerateArray()
            .Select(row => row.GetProperty("datasource").GetString()
                + (row.TryGetProperty("unreadableLogs", out JsonElement logs) ? logs.GetRawText() : " has no unreadableLogs")
                + row.GetProperty("serviceCounts").GetRawText()
                + row.GetProperty("countFailed").GetRawText())
            .ToArray();
        Assert.Equal(
            [
                "alpha[\"blizzard-access.log.1\",\"steam-access.log\"]{\"steam\":3}false",
                "beta[]{\"steam\":3}false"
            ],
            shown);
        foreach (Func<Task> total in new Func<Task>[]
                 {
                     () => fixture.Controller.GetServiceCountsAsync(CancellationToken.None),
                     () => fixture.CacheManagement.GetServiceLogCountsAsync(cancellationToken: CancellationToken.None)
                 })
        {
            ServiceUnavailableException refused = await Assert.ThrowsAsync<ServiceUnavailableException>(total);
            Assert.Equal("errors.logs.countFailed", refused.StageKey);
            Assert.Equal("alpha", refused.Context!["datasource"]);
        }
    }

    internal static void WriteChild(string path, string body) => ExecutableFile.Write(path, "#!/bin/sh\n" + body);

    /// <summary>The status and body the page receives.</summary>
    private static string Answer(ActionResult<List<DatasourceServiceCountsResponse>> reply)
    {
        var (status, body) = reply.Result is ObjectResult result
            ? (result.StatusCode, result.Value)
            : ((int?)200, (object?)reply.Value);
        return $"{status} {JsonSerializer.Serialize(body, JsonSerializerOptions.Web)}";
    }
}
