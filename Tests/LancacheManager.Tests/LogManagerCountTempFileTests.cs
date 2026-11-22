using System.Reflection;
using System.Runtime.Versioning;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A log count the server starts without a progress file of its own writes its answer to a temp file it makes
/// for the call. A count whose child fails leaves nothing behind in the temp folder. The stand-in child is a shell
/// script; the shipped image is Linux.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LogManagerCountTempFileTests
{
    [LinuxFact]
    public async Task AFailedLogCountLeavesNoTempFileBehindAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // The child records the output file it was handed, then fails. The path resolver stand-in names
            // the log manager binary after the method that resolves it.
            var outputFileRecord = Path.Combine(root, "output-file.txt");
            var child = Path.Combine(root, nameof(IPathResolver.GetRustLogManagerPath));
            File.WriteAllText(child, $"#!/bin/sh\nprintf '%s' \"$3\" > '{outputFileRecord}'\nexit 1\n");
            File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var pathResolver = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
            ((PathResolverProxy)(object)pathResolver).Root = root;
            using var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
            var helper = new RustProcessHelper(
                NullLogger<RustProcessHelper>.Instance,
                processManager,
                pathResolver,
                operationTracker: null!)
            {
                OomGroupPath = Path.Combine(root, "memory.oom.group")
            };

            var result = await helper.RunLogManagerAsync("count", Path.Combine(root, "logs"));

            Assert.False(result.Success);
            var outputFile = await File.ReadAllTextAsync(outputFileRecord);
            Assert.False(File.Exists(outputFile),
                $"the failed count left its temp file {outputFile} behind");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
