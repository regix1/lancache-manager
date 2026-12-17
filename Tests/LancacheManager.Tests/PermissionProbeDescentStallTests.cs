using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A permission probe re-runs the bare-metal <c>&lt;logs&gt;</c> to <c>&lt;logs&gt;/http</c> descent before it checks the
/// log folder. When an <c>http/</c> folder with per-service logs appears after startup, that probe is the read that moves
/// the datasource's log folder. If the mount then stalls inside that same read, every later ask of the datasource's log
/// folder must be refused at once with the log mount's reason, the way a stall of an unmoved folder is, and must not start
/// a second blocked read that holds its caller for another answer limit.
/// </summary>
public sealed class PermissionProbeDescentStallTests
{
    private const string LogMountNotAnswering = "errors.logs.mountNotAnswering";

    /// <summary>One answer limit for the stalled probe, with room for the run around it.</summary>
    private static readonly TimeSpan AnswerWindow = LogMount.AnswerLimit + TimeSpan.FromSeconds(15);

    /// <summary>
    /// A refusal of a folder already known to be stalled needs no read of the mount, so it comes well inside one answer
    /// limit; a second blocked read takes the whole limit.
    /// </summary>
    private static readonly TimeSpan RefusalWindow = LogMount.AnswerLimit / 2;

    [Fact]
    public async Task AskOfTheLogFolderAfterAStalledProbeMovedItIsRefusedAtOnceAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "lm-descent-stall-" + Guid.NewGuid().ToString("N"));
        IPathResolver folders = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)folders).Root = root;
        string cachePath = Path.Combine(root, "cache");
        string logsRoot = Path.Combine(root, "logs");
        string httpFolder = Path.Combine(logsRoot, "http");
        Directory.CreateDirectory(cachePath);
        Directory.CreateDirectory(logsRoot);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LanCache:DataSources:0:Name"] = "alpha",
                ["LanCache:DataSources:0:CachePath"] = cachePath,
                ["LanCache:DataSources:0:LogPath"] = logsRoot,
                ["LanCache:DataSources:0:Enabled"] = "true"
            })
            .Build();
        var checks = new StalledCacheMountProbeTests.HeldWriteChecks(folders, httpFolder);
        var datasources = new DatasourceService(configuration, checks.Paths, NullLogger<DatasourceService>.Instance);
        var capabilities = new DatasourceCapabilityService(datasources);
        ResolvedDatasource datasource = Assert.Single(datasources.GetDatasources());
        Assert.Equal(logsRoot, datasource.LogPath);

        // A bare-metal nginx starts writing its per-service logs under http/ after startup, so the next permission
        // probe's descent moves the log folder, and the mount stalls on the probe of the moved folder.
        Directory.CreateDirectory(httpFolder);
        await File.WriteAllTextAsync(Path.Combine(httpFolder, "steam-access.log"), string.Empty);
        checks.HoldFrom(1);

        var laterAsks = new List<Task>();
        try
        {
            Task stalledProbe = datasources.RefreshPermissionsAsync(CancellationToken.None);
            Exception? probeLate = await Record.ExceptionAsync(() => stalledProbe.WaitAsync(AnswerWindow));
            Assert.False(
                probeLate is TimeoutException,
                $"the stalled permission probe was still waiting {AnswerWindow.TotalSeconds:0} s after it started");
            Assert.Equal(httpFolder, datasource.LogPath);

            var askers = new (string Name, Func<Task> Ask, bool RefusalVisible)[]
            {
                ("the next permission refresh", () => datasources.RefreshPermissionsAsync(CancellationToken.None), false),
                ("the datasource's capability read", () => Task.Run(() => capabilities.GetCapabilities(datasource)), true),
                ("the all-datasources key-scheme guard", () => capabilities.CheckAllCanMapLogicalObjectsAsync(CancellationToken.None), true)
            };
            Assert.NotEmpty(askers);

            var problems = new List<string>();
            foreach ((string name, Func<Task> ask, bool refusalVisible) in askers)
            {
                Task asked = ask();
                laterAsks.Add(asked);
                Exception? ended = await Record.ExceptionAsync(() => asked.WaitAsync(RefusalWindow));
                string? problem = ended switch
                {
                    TimeoutException => $"was still waiting on the stalled log folder {RefusalWindow.TotalSeconds:0} s later, so"
                        + " it started a second blocked read instead of being refused at once",
                    ServiceUnavailableException { StageKey: LogMountNotAnswering } => null,
                    null when refusalVisible => "answered from a new read of the stalled log folder instead of being refused"
                        + " with the log mount's reason",
                    null => null,
                    ApiException keyed => $"ended with {keyed.GetType().Name} {keyed.StageKey} instead of the log mount's reason",
                    _ => $"ended with {ended.GetType().Name} instead of the log mount's reason"
                };
                if (problem is not null)
                {
                    problems.Add($"{name} {problem}");
                }
            }

            Assert.True(
                problems.Count == 0,
                $"after the permission probe that moved the log folder from {logsRoot} to {httpFolder} stalled:\n"
                + string.Join("\n", problems));
        }
        finally
        {
            checks.Answer();
            await Task.WhenAny(Task.WhenAll(laterAsks), Task.Delay(AnswerWindow));
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
