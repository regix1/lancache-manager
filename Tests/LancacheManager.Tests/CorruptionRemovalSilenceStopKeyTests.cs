using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A repair stops a child that prints no progress and uses no CPU time, and its card says so in the reader's
/// language by the stoppedWithoutProgress key. The corruption removal's log step runs corruption_manager remove-logs;
/// when the repair stops it, the caller still gets that key, thrown or on the result, and not only its English
/// text. The stand-in binary is a shell script that sleeps, and the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class CorruptionRemovalSilenceStopKeyTests
{
    [LinuxFact]
    public async Task ASilentCorruptionRemovalChildIsReportedByTheStopKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lm-silent-corruption-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)paths).Root = root;
            var binary = paths.GetRustCorruptionManagerPath();
            await File.WriteAllTextAsync(binary, "#!/bin/bash\nexec sleep 30\n");
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var helper = new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                paths,
                operationTracker: null!);
            RustProcessHelper.ChildSilenceLimit.Value = TimeSpan.FromSeconds(2);

            string seen;
            try
            {
                // Well under the script's own 30 s, so only the stop ends the run in time.
                var result = await helper.RunCorruptionManagerAsync(
                        "remove-logs",
                        Path.Combine(root, "logs"),
                        Path.Combine(root, "cache"),
                        "monolithic",
                        service: "steam",
                        evidenceFile: Path.Combine(root, "evidence.json"),
                        progressFile: Path.Combine(root, "progress.json"))
                    .WaitAsync(TimeSpan.FromSeconds(20));
                var carried = result.GetType()
                    .GetProperties()
                    .Where(property => property.PropertyType == typeof(string))
                    .Select(property => (string?)property.GetValue(result))
                    .ToList();
                if (carried.Contains(RustProcessHelper.SilenceStopStageKey))
                    return;
                seen = $"a result (success {result.Success}) whose text is \"{result.Error}\"";
            }
            catch (ApiException stopped) when (stopped.StageKey == RustProcessHelper.SilenceStopStageKey)
            {
                return;
            }

            Assert.Fail("the repair stopped the silent corruption_manager remove-logs, but its caller got "
                + seen + " and not the stoppedWithoutProgress key the card shows");
        }
        finally
        {
            RustProcessHelper.ChildSilenceLimit.Value = null;
            Directory.Delete(root, recursive: true);
        }
    }
}
