using System.Text.Json;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The lines nginx writes into a log the app replaced are copied into the new log. A copy that failed, or did not end
/// in time, may have added some of them or may still be adding them, so a second copy could store a request twice.
/// The way a log opens for appending is Linux's, where the app finds nginx.
/// </summary>
public sealed class LateLogLinesAfterAFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyThatDidNotEndWellIsTheLastOneAsync(bool runsOutOfTime)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var logs = new ReplacedLogs();
        string log = logs.Write("access.log", "kept\n");
        NginxLogRotationServiceTests.TestNginxLogRotationService service = logs.NewService(signalExitCode: 0);
        await using NginxReopenCheck check = await service.PrepareReopenCheckAsync([logs.Source], [log], expectsPublication: true);
        logs.Nginx.Write("first\n", log);
        File.Delete(log);
        await PublishAsync(check, (log, Deleted: false, ReadBytes: 5));
        TaskCompletionSource<bool>? mount = null;
        if (runsOutOfTime)
        {
            mount = await StalledCacheMountReasonTests.StallAsync(logs.Source.LogPath);
        }
        else
        {
            // A folder under the log's name refuses the copy at once.
            Directory.CreateDirectory(log);
        }

        LogRotationResult result = await service.CompleteReopenCheckAsync(check, physicalChange: true, CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        // From here on a copy would work: the mount answers and the log opens.
        mount?.SetResult(true);
        if (!runsOutOfTime) Directory.Delete(log);
        await File.WriteAllTextAsync(log, string.Empty, CancellationToken.None);
        logs.Nginx.Write("second\n", log);
        await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None);

        Assert.Equal(string.Empty, await File.ReadAllTextAsync(log, CancellationToken.None));
    }

    [Fact]
    public async Task AFailedSignalKeepsTheLinesLoggedBeforeItAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var logs = new ReplacedLogs();
        string replaced = logs.Write("access.log", "kept\n");
        string deletedRotation = logs.Write("access.log.1", "removed\n");
        string withoutMark = logs.Write("riot-access.log", "kept\n");
        NginxLogRotationServiceTests.TestNginxLogRotationService service = logs.NewService(signalExitCode: 1);
        await using NginxReopenCheck check = await service.PrepareReopenCheckAsync(
            [logs.Source], [replaced, deletedRotation, withoutMark], expectsPublication: true);
        foreach (string log in new[] { replaced, deletedRotation, withoutMark })
        {
            logs.Nginx.Write("late\n", log);
            File.Delete(log);
            if (log != deletedRotation) await File.WriteAllTextAsync(log, "kept\n", CancellationToken.None);
        }
        await PublishAsync(
            check,
            (replaced, Deleted: false, ReadBytes: 5),
            (deletedRotation, Deleted: true, ReadBytes: 8),
            (withoutMark, Deleted: false, ReadBytes: null));

        LogRotationResult result = await service.CompleteReopenCheckAsync(check, physicalChange: true, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(NginxReopenStatus.Failed, result.Status);
        // Read at once: these lines are in the log before nginx is told to reopen it.
        Assert.Equal("kept\nlate\n", await File.ReadAllTextAsync(replaced, CancellationToken.None));
        // nginx never got the signal and writes on into the old file.
        logs.Nginx.Write("later\n", replaced);
        await CacheScanDetectionPhaseTests.WaitUntilAsync(() => File.ReadAllText(replaced) == "kept\nlate\nlater\n");
        Assert.False(File.Exists(deletedRotation), "The app made a rotated log again that nginx does not write");
        Assert.Equal("kept\n", await File.ReadAllTextAsync(withoutMark, CancellationToken.None));
    }

    /// <summary>
    /// The child notes each log when it has replaced it. The host copies by these notes when the child was stopped
    /// before its result, when the result lacks a log, and when it is not read because no line was removed.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ANotedLogKeepsItsLateLinesWithoutAFullResultAsync(bool physicalChange, bool resultLacksALog)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var logs = new ReplacedLogs();
        string first = logs.Write("access.log", "kept\n");
        string cutOff = logs.Write("blizzard-access.log", "kept\n");
        string behindIt = logs.Write("riot-access.log", "kept\n");
        string anotherFile = logs.Write("steam-access.log", "kept\n");
        string[] all = [first, cutOff, behindIt, anotherFile];
        NginxLogRotationServiceTests.TestNginxLogRotationService service = logs.NewService(signalExitCode: 0);
        NginxReopenCheck check = await service.PrepareReopenCheckAsync([logs.Source], all, expectsPublication: true);
        string notes = check.ResultPath! + ".replaced";
        await using (check)
        {
            foreach (string log in all)
            {
                logs.Nginx.Write("late\n", log);
                File.Delete(log);
                await File.WriteAllTextAsync(log, "kept\n", CancellationToken.None);
            }
            NginxPublicationRecord notBound = Replaced(check, anotherFile, deleted: false, readBytes: 5);
            // A full disk cut the second note off, so the third one follows it without a line end of its own.
            await File.WriteAllTextAsync(
                notes,
                $"\n{Note(Replaced(check, first, deleted: false, readBytes: 5))}"
                + $"\n{Note(Replaced(check, cutOff, deleted: false, readBytes: 5))[..40]}"
                + $"\n{Note(Replaced(check, behindIt, deleted: false, readBytes: 5))}"
                + $"\n{Note(notBound with { OriginalIdentity = notBound.PublishedIdentity! })}",
                CancellationToken.None);
            if (resultLacksALog) await PublishAsync(check, (first, Deleted: false, ReadBytes: 5));
            // A cancel asks this to decide whether the child may finish, and a note is no result.
            Assert.Equal(resultLacksALog, check.Published);

            LogRotationResult result = await service.CompleteReopenCheckAsync(check, physicalChange, CancellationToken.None);

            Assert.Equal(!physicalChange, result.Success);
            Assert.Equal("kept\nlate\n", await File.ReadAllTextAsync(first, CancellationToken.None));
            Assert.Equal("kept\nlate\n", await File.ReadAllTextAsync(behindIt, CancellationToken.None));
            Assert.Equal("kept\n", await File.ReadAllTextAsync(cutOff, CancellationToken.None));
            Assert.Equal("kept\n", await File.ReadAllTextAsync(anotherFile, CancellationToken.None));
        }

        Assert.False(File.Exists(notes), "The notes were left behind");
    }

    private static string Note(NginxPublicationRecord record) => JsonSerializer.Serialize(record, JsonSerializerOptions.Web);

    // What the child says about a log: a replaced one has a new number, a deleted one has none.
    private static NginxPublicationRecord Replaced(NginxReopenCheck check, string path, bool deleted, long? readBytes)
    {
        NginxFileIdentity original = check.OriginalIdentities[path];
        NginxFileIdentity? published = deleted ? null : new NginxFileIdentity(original.First, original.Second + 1);
        return new NginxPublicationRecord(path, original, published, published, Changed: true, deleted, readBytes);
    }

    private static Task PublishAsync(NginxReopenCheck check, params (string Path, bool Deleted, long? ReadBytes)[] logs)
        => File.WriteAllTextAsync(
            check.ResultPath!,
            JsonSerializer.Serialize(
                new NginxPublicationResult(true, [.. logs.Select(log => Replaced(check, log.Path, log.Deleted, log.ReadBytes))]),
                JsonSerializerOptions.Web));

    /// <summary>A log folder whose files nginx holds open from the start.</summary>
    private sealed class ReplacedLogs : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "late-log-lines-" + Guid.NewGuid().ToString("N"));

        public ReplacedLogs()
        {
            Directory.CreateDirectory(Path.Combine(_root, "logs"));
            Source = NginxLogRotationServiceTests.CreateDatasource(
                "default", _root, Path.Combine(_root, "logs"), Path.Combine(_root, "logs", "access.log"));
        }

        public ResolvedDatasource Source { get; }

        public RequestsLoggedDuringALogRewriteTests.OpenLogs Nginx { get; } = new();

        public string Write(string name, string text)
        {
            string path = Path.Combine(Source.LogPath, name);
            File.WriteAllText(path, text);
            Nginx.Open(path);
            return path;
        }

        public NginxLogRotationServiceTests.TestNginxLogRotationService NewService(int signalExitCode)
            => new(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                new NginxLogRotationServiceTests.TestPathResolver(NullLogger.Instance) { Root = _root },
                TimeProvider.System)
            {
                OnCommand = command => command.Label == "host nginx writer identity"
                    ? new ProcessCommandResult { ExitCode = 0, Output = "81|start\n" }
                    : new ProcessCommandResult { ExitCode = signalExitCode }
            };

        public void Dispose()
        {
            Nginx.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
