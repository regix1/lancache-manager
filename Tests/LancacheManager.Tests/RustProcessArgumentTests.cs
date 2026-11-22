using System.Runtime.Versioning;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A game name reaches the removers and counters exactly as stored, so the rows they look up by
/// that name still match.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class RustProcessArgumentTests
{
    [LinuxTheory]
    [InlineData("Tom Clancy's Test (Edition) [EU]")]
    [InlineData("Tom Clancy's \"Test\" (Edition) [EU] \\ Gold")]
    [InlineData("Go! $HOME `id`; a | b & c < d > e {f}")]
    public async Task TheChildReceivesTheGameNameAsOneUnchangedArgumentAsync(string gameName)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var script = Path.Combine(root, "child.sh");
            File.WriteAllText(script, "#!/bin/sh\nprintf '[%s]' \"$@\"\n");
            File.SetUnixFileMode(
                script,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var helper = new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                processManager,
                pathResolver: null!,
                operationTracker: null!)
            {
                OomGroupPath = Path.Combine(root, "memory.oom.group")
            };
            var launch = helper.CreateProcessStartInfo(script, [gameName, "--keyless-name=" + gameName]);
            var output = await helper.RunTrackedProcessAsync(
                launch,
                operationId: null,
                CancellationToken.None,
                async process =>
                {
                    var printed = await process.StandardOutput.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    return printed;
                },
                "test");

            Assert.Equal($"[{gameName}][--keyless-name={gameName}]", output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
