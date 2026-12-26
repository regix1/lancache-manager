using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.RequestsLoggedDuringALogRewriteTests;

namespace LancacheManager.Tests;

/// <summary>
/// A removal replaces or deletes one log after the other, and nginx writes on into each old file until it is told to
/// open its logs again. Those requests reach the log under its name once, also when the removal fails on another log or
/// is canceled before it is through. The steps run the shipped programs, because the loss is in what such a program
/// leaves behind for the app: the variable names a folder with the Linux programs of <c>rust-processor</c>.
/// </summary>
public sealed class LateLogLinesOfAnUnfinishedRemovalTests
{
    private const string ProgramFolderVariable = "DS_IMPL_RUST_BIN_DIR";

    /// <summary>The service the removals take out of the logs. The lines that stay name another one.</summary>
    private const string Service = "riot";
    private const string RemovedUrl = "removed";
    // Three misses of one part of a file: the scan for corrupted files finds the cached part by this range.
    private static readonly string _removed = string.Concat(Enumerable.Repeat(
        Line(RemovedUrl, Service, "MISS")
            .Replace("\" 200 ", "\" 206 ", StringComparison.Ordinal)
            .Replace("\"-\"\n", "\"bytes=0-1023\"\n", StringComparison.Ordinal),
        3));
    private static readonly string[] _late = ["while-the-program-ran", "last-buffer", "after-the-reopen"];

    /// <summary>Every step that rewrites logs, by the file that runs it.</summary>
    private static readonly LogStep[] _steps =
    [
        new("LogPurgeRunner.cs", "cache_purge_log_entries", paths => paths.GetRustLogPurgePath(), ReadsEveryLog: true,
            (scene, cancellationToken) => scene.Host.Create<LogPurgeRunner>(scene.Nginx, NullLogger.Instance).RunAsync(
                scene.Repair.Id,
                scene.Datasource,
                new LogPurgeTargets(["/" + RemovedUrl], [], null),
                keepUnreadLines: false,
                onProgress: null,
                cancellationToken)),
        new("CorruptionDetectionService.cs", "cache_corruption", paths => paths.GetRustCorruptionManagerPath(), ReadsEveryLog: true,
            (scene, cancellationToken) => scene.Host.Create<CorruptionDetectionService>(scene.Nginx).RunCorruptionLogStepAsync(
                scene.Repair.Id,
                scene.Datasource,
                Service,
                scene.EvidencePath,
                "monolithic",
                onProgress: null,
                cancellationToken)),
        // Deletes the logs of the service first and then rewrites the shared log; it reads no log of another service.
        new("RustLogRemovalService.cs", "log_service_manager", paths => paths.GetRustLogManagerPath(), ReadsEveryLog: false,
            (scene, cancellationToken) => scene.Host.Create<RustLogRemovalService>(scene.Nginx)
                .ResumeRepairAsync(scene.Repair, cancellationToken))
    ];

    // About a billion empty lines in a megabyte: reading them takes a program minutes.
    private static readonly Lazy<byte[]> _slowArchive = new(() => Archive(Enumerable.Repeat(new string('\n', 1024 * 1024), 1024)));

    // An archive that ends in the middle: damaged, or still being written by logrotate.
    private static readonly Lazy<byte[]> _cutArchive = new(() =>
    {
        byte[] whole = Archive(Enumerable.Range(0, 5000).Select(number => Line($"older-{number}")));
        return whole[..(whole.Length / 2)];
    });

    /// <summary>
    /// The replaced log keeps its late lines whatever another log does: an archive that is damaged, before and after it,
    /// and one that logrotate is still writing beside the plain log it is made from. A damaged log fails the removal.
    /// </summary>
    [DatasourceRemovalTests.PostgresSchemaRun(ProgramFolderVariable)]
    public async Task AnotherLogCostsTheReplacedOneNoRequestAsync()
    {
        AssertEveryStepIsListed();
        var cases = new List<Task<string?>>();
        foreach (LogStep step in _steps)
        {
            cases.Add(RunAsync(step, "a damaged older log of the series", "access.log.1.gz"));
            if (step.ReadsEveryLog)
                cases.Add(RunAsync(step, "a damaged log of another series", "steam-access.log.1.gz"));
            cases.Add(RunAsync(step, "a log that logrotate is compressing", "access.log.1.gz", plainCopy: "access.log.1"));
        }
        Report(await Task.WhenAll(cases));

        static async Task<string?> RunAsync(LogStep step, string other, string archive, string? plainCopy = null)
        {
            await using Scene scene = await Scene.CreateAsync(step, holdAtTheEnd: true, ("access.log", _removed + Line("kept")));
            await File.WriteAllBytesAsync(scene.Log(archive), _cutArchive.Value);
            if (plainCopy is not null) await File.WriteAllTextAsync(scene.Log(plainCopy), Line("kept"));

            Exception? error = await scene.RunToTheEndAsync();

            List<string> wrong = await scene.WrongAsync(("access.log", ["kept", .. _late]));
            if (plainCopy is null && error is null) wrong.Add("the removal does not say that it failed");
            return Told(step, other, wrong);
        }
    }

    /// <summary>
    /// A person cancels while the program still works on a large log. The log it is already through with was rewritten,
    /// or deleted because every line of it had to go.
    /// </summary>
    [DatasourceRemovalTests.PostgresSchemaRun(ProgramFolderVariable)]
    public async Task ACancelCostsTheLogsAlreadyReplacedNoRequestAsync()
    {
        AssertEveryStepIsListed();
        var cases = new List<Task<string?>>();
        foreach (LogStep step in _steps)
        {
            if (step.ReadsEveryLog)
            {
                cases.Add(RunAsync(step, done: "access.log", deleted: false, slow: "steam-access.log.1.gz", current: "steam-access.log"));
                cases.Add(RunAsync(step, done: "access.log", deleted: true, slow: "steam-access.log.1.gz", current: "steam-access.log"));
            }
            else
            {
                cases.Add(RunAsync(step, done: $"{Service}-access.log", deleted: true, slow: "access.log.1.gz", current: "access.log"));
            }
        }
        Report(await Task.WhenAll(cases));

        static async Task<string?> RunAsync(LogStep step, string done, bool deleted, string slow, string current)
        {
            await using Scene scene = await Scene.CreateAsync(
                step, holdAtTheEnd: false, (done, deleted ? _removed : _removed + Line("kept")), (current, Line("kept")));
            await File.WriteAllBytesAsync(scene.Log(slow), _slowArchive.Value);

            Exception? error = await scene.CancelWhileItReadsAsync(slow, done);

            Assert.True(error is OperationCanceledException, $"{step.File} was not canceled, so this case proves nothing: {error}");
            List<string> wrong = await scene.WrongAsync(
                (done, deleted ? _late : ["kept", .. _late]),
                (current, ["kept", .. _late]));
            return Told(step, $"canceled after it {(deleted ? "deleted" : "rewrote")} {done}", wrong);
        }
    }

    /// <summary>
    /// The log of a service that was logged nothing yet holds no line to count, and the removal deletes it all the same.
    /// </summary>
    [DatasourceRemovalTests.PostgresSchemaRun(ProgramFolderVariable)]
    public async Task AnEmptyLogThatIsDeletedCostsNoRequestAsync()
    {
        LogStep step = _steps.Single(candidate => !candidate.ReadsEveryLog);
        string empty = $"{Service}-access.log";
        await using Scene scene = await Scene.CreateAsync(step, holdAtTheEnd: true, (empty, ""), ("access.log", Line("kept")));

        Exception? error = await scene.RunToTheEndAsync();

        Assert.True(error is null, $"the removal failed: {error}");
        Report(Told(step, $"deleted an empty {empty}", await scene.WrongAsync((empty, _late), ("access.log", ["kept", .. _late]))));
    }

    private static void AssertEveryStepIsListed()
    {
        string source = Path.Combine(EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager");
        List<string> rewriting = [.. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadLines(file).Any(line => line.Contains("expectsPublication: true", StringComparison.Ordinal)))
            .Select(file => Path.GetFileName(file))
            .Order(StringComparer.Ordinal)];
        Assert.NotEmpty(rewriting);
        Assert.Equal(rewriting, _steps.Select(step => step.File).Order(StringComparer.Ordinal));
    }

    private static string? Told(LogStep step, string what, List<string> wrong)
        => wrong.Count == 0 ? null : $"{step.Program}, {what}: {string.Join("; ", wrong)}";

    private static void Report(params string?[] outcomes)
    {
        string[] wrong = [.. outcomes.OfType<string>()];
        Assert.True(wrong.Length == 0, string.Join(Environment.NewLine, wrong));
    }

    private static byte[] Archive(IEnumerable<string> parts)
    {
        using var archive = new MemoryStream();
        using (var gzip = new GZipStream(archive, CompressionLevel.Fastest))
        {
            foreach (string part in parts) gzip.Write(Encoding.UTF8.GetBytes(part));
        }
        return archive.ToArray();
    }

    /// <param name="File">The source file that runs the step.</param>
    private sealed record LogStep(
        string File,
        string Program,
        Func<IPathResolver, string> ProgramPath,
        bool ReadsEveryLog,
        Func<Scene, CancellationToken, Task> RunAsync);

    /// <summary>One datasource whose logs nginx holds open, and a step that runs its shipped program.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        private readonly LogStep _step;
        private readonly TestDatabase _database;
        private readonly OpenLogs _openLogs;

        private Scene(LogStep step, ForceStoppedOwnerHost host, TestDatabase database, IEnumerable<string> logs)
        {
            _step = step;
            _database = database;
            Host = host;
            Datasource = host.Services.GetRequiredService<DatasourceService>().GetDatasource("alpha")!;
            _openLogs = new OpenLogs([.. logs.Select(Log)]);
            Nginx = new NginxLogRotationServiceTests.TestNginxLogRotationService(
                NullLogger<NginxLogRotationService>.Instance,
                new ConfigurationBuilder().Build(),
                new ProcessManager(NullLogger<ProcessManager>.Instance),
                host.Services.GetRequiredService<IPathResolver>(),
                TimeProvider.System)
            {
                OnCommand = command =>
                {
                    if (command.Label == "host nginx writer identity")
                        return new ProcessCommandResult { ExitCode = 0, Output = "81|start\n" };
                    // nginx writes the lines it holds back into the old files before it opens the logs again.
                    _openLogs.Write(Line("last-buffer"));
                    _openLogs.Reopen();
                    return new ProcessCommandResult { ExitCode = 0 };
                }
            };
            Repair = OperationRepairTests.NewCorruptionRemoval(Guid.NewGuid(), Datasource);
            if (!step.ReadsEveryLog)
            {
                Repair = new OperationRepair
                {
                    Id = Guid.NewGuid(),
                    Type = OperationType.LogRemoval,
                    Name = "Log Removal",
                    StartedAt = DateTime.UtcNow,
                    LogRemoval = new LogRemovalRepair { Service = Service },
                    Sources = [new OperationRepairSource { Datasource = Datasource.Name, LogRoot = Datasource.LogPath }]
                };
            }
        }

        public ForceStoppedOwnerHost Host { get; }
        public ResolvedDatasource Datasource { get; }
        public NginxLogRotationService Nginx { get; }
        public OperationRepair Repair { get; }
        public string EvidencePath => Path.Combine(Host.Root, "evidence.json");
        private string ProgramIdPath => Path.Combine(Host.Root, "program-id");
        private string EndedPath => Path.Combine(Host.Root, "program-ended");
        private string GoOnPath => Path.Combine(Host.Root, "go-on");

        public string Log(string name) => Path.Combine(Datasource.LogPath, name);

        /// <param name="holdAtTheEnd">The program is through with every log and does not exit before the test lets it.</param>
        public static async Task<Scene> CreateAsync(LogStep step, bool holdAtTheEnd, params (string Name, string Text)[] logs)
        {
            ForceStoppedOwnerHost host = await ForceStoppedOwnerHost.CreateAsync();
            string folder = Path.Combine(host.Root, "logs", "alpha");
            foreach ((string name, string text) in logs) await File.WriteAllTextAsync(Path.Combine(folder, name), text);
            var scene = new Scene(step, host, await TestDatabase.CreateAsync(), logs.Select(log => log.Name));

            string program = Path.Combine(Environment.GetEnvironmentVariable(ProgramFolderVariable)!, step.Program);
            Assert.True(File.Exists(program), $"{program} is missing");
            string database = "postgres://lancache:lancache@127.0.0.1:5432/lancache_tests?options="
                + Uri.EscapeDataString($"-csearch_path={scene._database.Schema},public");
            ExecutableFile.Write(step.ProgramPath(host.Services.GetRequiredService<IPathResolver>()), string.Join('\n',
            [
                "#!/bin/sh",
                // One worker: the program opens a log only when it is through with the one before it.
                $"export RAYON_NUM_THREADS=1 TZ=UTC DATABASE_URL='{database}'",
                .. holdAtTheEnd
                    ? new[]
                    {
                        $"'{program}' \"$@\"",
                        "ended=$?",
                        $"touch '{scene.EndedPath}'",
                        $"while [ ! -f '{scene.GoOnPath}' ]; do sleep 0.05; done",
                        "exit $ended"
                    }
                    : [$"echo $$ > '{scene.ProgramIdPath}'", $"exec '{program}' \"$@\""],
                ""
            ]));
            if (step.Program == "cache_corruption") await scene.WriteEvidenceAsync(program);
            OperationStateService repairs = host.Services.GetRequiredService<OperationStateService>();
            await repairs.PrepareRepairAsync(scene.Repair, CancellationToken.None);
            // The record a repair reads back: the step has started and its positions were not kept.
            scene.Repair.Sources[0].LogRewriteStarted = true;
            return scene;
        }

        /// <summary>Runs the step while nginx logs on after the program is through with the logs. Gives its error.</summary>
        public async Task<Exception?> RunToTheEndAsync()
        {
            Task run = Task.Run(() => _step.RunAsync(this, CancellationToken.None));
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => File.Exists(EndedPath) || run.IsCompleted);
            Assert.True(File.Exists(EndedPath), $"{_step.Program} did not run: {run.Exception}");
            _openLogs.Write(Line("while-the-program-ran"));
            await File.WriteAllTextAsync(GoOnPath, "");
            return await EndAsync(run);
        }

        /// <summary>
        /// Cancels the step once the program is through with <paramref name="done"/> and reads <paramref name="slow"/>.
        /// </summary>
        public async Task<Exception?> CancelWhileItReadsAsync(string slow, string done)
        {
            NginxFileIdentity before = NginxWriterProbe.ReadIdentity(Log(done));
            using var stop = new CancellationTokenSource();
            Task run = Task.Run(() => _step.RunAsync(this, stop.Token));
            await CacheScanDetectionPhaseTests.WaitUntilAsync(() => run.IsCompleted
                || ((!File.Exists(Log(done)) || NginxWriterProbe.ReadIdentity(Log(done)) != before) && ProgramHasOpen(Log(slow))));
            Assert.False(run.IsCompleted, $"{_step.Program} ended before the cancel: {run.Exception}");
            _openLogs.Write(Line("while-the-program-ran"));
            stop.Cancel();
            return await EndAsync(run);
        }

        private async Task<Exception?> EndAsync(Task run)
        {
            Exception? error = await Record.ExceptionAsync(() => run.WaitAsync(ForceStoppedOwnerHost.Timeout));
            Assert.False(error is TimeoutException, $"the step of {_step.File} did not end");
            _openLogs.Write(Line("after-the-reopen"));
            return error;
        }

        private bool ProgramHasOpen(string log)
            => File.Exists(ProgramIdPath)
                && File.ReadAllText(ProgramIdPath).Trim() is { Length: > 0 } id
                && Directory.GetFileSystemEntries($"/proc/{id}/fd").Any(file => new FileInfo(file).LinkTarget == log);

        public Task<List<string>> WrongAsync(params (string Name, string[] Lines)[] expected)
            => WrongLinesAsync(expected.ToDictionary(log => Log(log.Name), log => log.Lines));

        // What a scan stored about a cached file that was requested three times without a hit.
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Security",
            "CA5351:Do Not Use Broken Cryptographic Algorithms",
            Justification = "The test must reproduce nginx's fixed MD5 cache-key path.")]
        private async Task WriteEvidenceAsync(string program)
        {
            const string scanStarted = "2026-10-01T12:00:00Z";
            string key = $"{Service}/{RemovedUrl}bytes=0-1048575";
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
            string cached = Path.Combine(Datasource.CachePath, hash[^2..], hash[^4..^2], hash);
            Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
            await File.WriteAllTextAsync(cached,
                $"\nKEY: {key}\nHTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-1048575/1048576\r\n\r\nbody");
            File.SetLastWriteTimeUtc(cached, new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc));

            JsonObject found = await CorruptionEvidenceFile.ScanAsync(
                program,
                Datasource.LogPath,
                Datasource.CachePath,
                Path.Combine(Host.Root, "report.json"),
                Datasource.Name,
                "--scan-started-utc",
                scanStarted);
            await CorruptionEvidenceFile.WriteAsync(
                EvidencePath,
                found,
                found["contract_version"]!,
                found["detection_method"]!,
                Datasource.Name,
                scanStarted);
        }

        public async ValueTask DisposeAsync()
        {
            _openLogs.Dispose();
            await Host.DisposeAsync();
            await _database.DisposeAsync();
        }
    }
}
