using System.Diagnostics;
using System.Text.Json.Nodes;

namespace LancacheManager.Tests;

/// <summary>
/// The evidence file of a Corruption Removal, made by the shipped program from logs and one cached file that was
/// requested three times without a hit.
/// </summary>
internal static class CorruptionEvidenceFile
{
    /// <summary>Runs the program's scan and returns its report, whose one candidate names the datasource.</summary>
    /// <param name="options">What follows the report's path on the command line.</param>
    internal static async Task<JsonObject> ScanAsync(
        string program,
        string logs,
        string cache,
        string reportPath,
        string datasource,
        params string[] options)
    {
        var detect = new ProcessStartInfo(program, ["detect", logs, cache, reportPath, .. options])
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using Process? scan = Process.Start(detect);
        Assert.NotNull(scan);
        Task<string> log = scan.StandardError.ReadToEndAsync();
        await scan.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(scan.ExitCode == 0, await log);
        JsonObject report = JsonNode.Parse(await File.ReadAllTextAsync(reportPath))!.AsObject();
        JsonNode? candidate = Assert.Single(report["candidates"]!.AsArray());
        candidate!["datasource"] = datasource;
        return report;
    }

    internal static Task WriteAsync(
        string evidencePath,
        JsonObject report,
        JsonNode contractVersion,
        JsonNode detectionMethod,
        string datasource,
        string scanStarted)
        => File.WriteAllTextAsync(evidencePath, new JsonObject
        {
            ["contract_version"] = contractVersion.DeepClone(),
            ["scan_id"] = Guid.NewGuid().ToString(),
            ["scan_started_utc"] = scanStarted,
            ["detection_method"] = detectionMethod.DeepClone(),
            ["threshold"] = 3,
            ["datasource"] = datasource,
            ["candidates"] = report["candidates"]!.DeepClone()
        }.ToJsonString());
}
