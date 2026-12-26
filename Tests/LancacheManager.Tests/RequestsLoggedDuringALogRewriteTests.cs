using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// nginx keeps a log open that a removal replaced or deleted, and writes on into it until it was told to open the log
/// again; it writes its waiting buffer into the old file just before that. The import reads only the file under the
/// log's name, so each of those requests has to be there once, or it never reaches Downloads or the Dashboard.
/// </summary>
public sealed class RequestsLoggedDuringALogRewriteTests
{
    private static readonly string[] _recordFields = ["TargetPath", "OriginalIdentity", "TemporaryIdentity", "PublishedIdentity", "Changed", "Deleted"];

    /// <param name="lastBufferAfterTheSignal">The signal's command only sends the signal: nginx acts on it at once or a
    /// moment after the command has returned.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachRequestReachesTheLogUnderItsNameOnceAsync(bool lastBufferAfterTheSignal)
    {
        string root = Path.Combine(Path.GetTempPath(), "requests-during-rewrite-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(root, "logs");
        Directory.CreateDirectory(logs);
        string replaced = Path.Combine(logs, "access.log");
        string deleted = Path.Combine(logs, "steam-access.log");
        string untouched = Path.Combine(logs, "riot-access.log");
        string[] paths = [replaced, deleted, untouched];
        // nginx writes its buffer in blocks, so the program can find half a line at the end of a log.
        string split = Line("split");
        await File.WriteAllTextAsync(replaced, Line("removed") + Line("kept") + split[..40]);
        await File.WriteAllTextAsync(deleted, Line("removed"));
        await File.WriteAllTextAsync(untouched, Line("kept"));
        using var nginx = new OpenLogs(paths);
        var service = new NginxLogRotationServiceTests.TestNginxLogRotationService(
            NullLogger<NginxLogRotationService>.Instance,
            new ConfigurationBuilder().Build(),
            new ProcessManager(NullLogger<ProcessManager>.Instance),
            new NginxLogRotationServiceTests.TestPathResolver(NullLogger.Instance) { DockerSocketAvailable = false, Root = root },
            TimeProvider.System);
        Task reopened = Task.CompletedTask;
        service.OnCommandAsync = (command, _) =>
        {
            if (command.Label == "host nginx writer identity")
                return Task.FromResult(new ProcessCommandResult { ExitCode = 0, Output = "81|start\n" });
            Assert.Equal("host nginx verified reopen", command.Label);
            void ActOnTheSignal()
            {
                nginx.Write(Line("last-buffer"));
                nginx.Reopen();
            }
            if (lastBufferAfterTheSignal) reopened = Task.Run(ActOnTheSignal, CancellationToken.None);
            else ActOnTheSignal();
            return Task.FromResult(new ProcessCommandResult { ExitCode = 0 });
        };
        ResolvedDatasource source = NginxLogRotationServiceTests.CreateDatasource("default", root, logs, replaced);

        try
        {
            LogRotationResult result;
            await using (NginxReopenCheck check = await service.PrepareReopenCheckAsync([source], paths, expectsPublication: true))
            {
                // The program reads each log to its end, and nginx writes on before the new file is in place.
                byte[] read = await File.ReadAllBytesAsync(replaced);
                long readTo = Array.LastIndexOf(read, (byte)'\n') + 1;
                long deletedAt = new FileInfo(deleted).Length;
                nginx.Write(split[40..], replaced);
                nginx.Write(Line("before-the-replacement"));
                string temporary = replaced + ".tmp";
                await File.WriteAllTextAsync(temporary, Line("kept"));
                NginxFileIdentity published = NginxWriterProbe.ReadIdentity(temporary);
                File.Move(temporary, replaced, overwrite: true);
                File.Delete(deleted);
                await PublishAsync(
                    check,
                    Stated(new NginxPublicationRecord(
                        replaced, check.OriginalIdentities[replaced], published, published, Changed: true, Deleted: false), readTo),
                    Stated(new NginxPublicationRecord(
                        deleted, check.OriginalIdentities[deleted], null, null, Changed: true, Deleted: true), deletedAt),
                    Stated(new NginxPublicationRecord(
                        untouched, check.OriginalIdentities[untouched], null, check.OriginalIdentities[untouched], Changed: false, Deleted: false),
                        new FileInfo(untouched).Length));
                nginx.Write(Line("before-the-signal"));

                result = await service.CompleteReopenCheckAsync(check, physicalChange: true, CancellationToken.None);
                await reopened;
                nginx.Write(Line("after-the-reopen"));
            }

            Assert.True(result.Success, result.ErrorMessage);
            string[] late = ["before-the-replacement", "before-the-signal", "last-buffer", "after-the-reopen"];
            var expected = new Dictionary<string, string[]>
            {
                [replaced] = ["kept", "split", .. late],
                [deleted] = late,
                [untouched] = ["kept", .. late]
            };
            List<string> wrong = await WrongLinesAsync(expected);
            Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        }
        finally
        {
            nginx.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Waits until each log holds the <see cref="Line"/> of every name <paramref name="expected"/> has for it, and
    /// tells which are missing and what else is there.
    /// </summary>
    internal static async Task<List<string>> WrongLinesAsync(IReadOnlyDictionary<string, string[]> expected)
    {
        // The last buffer may be copied after the check has ended, so the logs get the time a signal takes.
        await Record.ExceptionAsync(() => CacheScanDetectionPhaseTests.WaitUntilAsync(
            () => expected.All(log => log.Value.All(name => File.ReadAllText(log.Key).Contains(Line(name), StringComparison.Ordinal)))));
        var wrong = new List<string>();
        foreach ((string path, string[] names) in expected)
        {
            List<string> found = [.. File.ReadAllLines(path)];
            string[] missing = [.. names.Where(name => !found.Remove(Line(name).TrimEnd('\n')))];
            if (missing.Length + found.Count > 0)
            {
                wrong.Add($"{Path.GetFileName(path)}: not in the log: {string.Join(", ", missing)}; "
                    + $"there a second time or not a request of its own: {string.Join(" | ", found)}");
            }
        }
        return wrong;
    }

    internal static string Line(string name, string service = "steam", string cacheStatus = "HIT")
        => $"[{service}] 192.0.2.10 / - - - [01/Oct/2026:10:00:00 +0000] \"GET /{name} HTTP/1.1\" 200 1024 \"-\" \"Test\" \"{cacheStatus}\" \"cdn.test\" \"-\"\n";

    // What the program states about one log. The byte it read the log up to goes into the field the record has for it,
    // whatever its name; a record without such a field states nothing.
    private static JsonObject Stated(NginxPublicationRecord record, long readTo)
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonObject stated = JsonSerializer.SerializeToNode(record, web)!.AsObject();
        foreach (string field in typeof(NginxPublicationRecord).GetProperties().Select(property => property.Name).Except(_recordFields))
            stated[JsonNamingPolicy.CamelCase.ConvertName(field)] = readTo;
        return stated;
    }

    private static Task PublishAsync(NginxReopenCheck check, params JsonObject[] records)
        => File.WriteAllTextAsync(
            check.ResultPath!,
            new JsonObject { ["success"] = true, ["files"] = new JsonArray([.. records]) }.ToJsonString());

    /// <summary>The logs as nginx holds them: a write goes to the file that was opened, whatever its name is by now.</summary>
    internal sealed class OpenLogs : IDisposable
    {
        private readonly Dictionary<string, FileStream> _open = [];

        public OpenLogs(params string[] paths)
        {
            foreach (string path in paths) Open(path);
        }

        // The app opens and appends to the same files.
        public void Open(string path)
            => _open[path] = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>Writes <paramref name="text"/> to the log opened as <paramref name="path"/>, or to every log.</summary>
        public void Write(string text, string? path = null)
        {
            foreach ((string name, FileStream log) in _open)
            {
                if (path is not null && name != path) continue;
                log.Write(Encoding.UTF8.GetBytes(text));
                log.Flush();
            }
        }

        public void Reopen()
        {
            foreach (string path in _open.Keys.ToList())
            {
                _open[path].Dispose();
                Open(path);
            }
        }

        public void Dispose()
        {
            foreach (FileStream log in _open.Values) log.Dispose();
        }
    }
}
