using System.Runtime.Versioning;
using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The Log Removal card reads each datasource's service counts. A datasource whose count could not be
/// read (the count child failed) is not an empty log: its answer must differ from the answer for a log
/// the count read and found empty, so the card can show the failure instead of "0 entries". The stand-in
/// log manager is a shell script; the shipped image is Linux.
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

    private static void WriteChild(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The status and body the page receives.</summary>
    private static string Answer(ActionResult<List<DatasourceServiceCountsResponse>> reply)
    {
        var (status, body) = reply.Result is ObjectResult result
            ? (result.StatusCode, result.Value)
            : ((int?)200, (object?)reply.Value);
        return $"{status} {JsonSerializer.Serialize(body, JsonSerializerOptions.Web)}";
    }
}
