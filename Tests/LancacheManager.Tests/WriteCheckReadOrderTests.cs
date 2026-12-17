using System.Text.RegularExpressions;
using LancacheManager.Core.Services;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// Two permission refreshes can check one folder at the same time, and the one that started first can be the one that
/// reads the folder last, for example when its check waits on a slow mount. Whatever order the two start and read in,
/// the stored write access is the answer of the read made last, since that is how the folder is now.
/// </summary>
public sealed partial class WriteCheckReadOrderTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private static readonly string[] Steps = ["first starts", "second starts", "first reads", "second reads"];

    [Fact]
    public async Task TheFolderReadLastIsTheStoredWriteAccessAsync()
    {
        var members = new (string Property, string Name, Func<ResolvedDatasource, string> Folder, Func<DatasourceService, bool> Stored)[]
        {
            (nameof(ResolvedDatasource.CachePath), "cache", alpha => alpha.CachePath, datasources => datasources.IsCacheWritable("alpha")),
            (nameof(ResolvedDatasource.LogPath), "log", alpha => alpha.LogPath, datasources => datasources.IsLogsWritable("alpha"))
        };
        Assert.NotEmpty(members);

        string source = File.ReadAllText(Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", "Core", "Services", "System", "DatasourceService.cs"));
        List<string> found = ProbedFolder().Matches(source).Select(match => match.Groups["folder"].Value).Distinct().ToList();
        Assert.NotEmpty(found);
        string[] notDriven = found.Except(members.Select(member => member.Property), StringComparer.Ordinal).ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these folders are probed for write access with no member here to check: {string.Join(", ", notDriven)}");

        List<string[]> orders = KeptEndingPerScheduleTests.Orders(Steps.Length)
            .Select(indexes => indexes.Select(index => Steps[index]).ToArray())
            .Where(order => Array.IndexOf(order, "first starts") < Array.IndexOf(order, "first reads")
                && Array.IndexOf(order, "second starts") < Array.IndexOf(order, "second reads"))
            .ToList();

        var problems = new List<string>();
        foreach ((string Property, string Name, Func<ResolvedDatasource, string> Folder, Func<DatasourceService, bool> Stored) member in members)
        {
            foreach (bool firstReadWritable in new[] { false, true })
            {
                foreach (string[] order in orders)
                {
                    string? problem = await CheckAsync(member.Name, member.Folder, member.Stored, firstReadWritable, order);
                    if (problem is not null)
                    {
                        problems.Add(problem);
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Runs two permission refreshes whose checks of alpha's <paramref name="name"/> folder each wait before reading it,
    /// in <paramref name="order"/>; the folder is writable at the first read made when <paramref name="firstReadWritable"/>
    /// and changes before the second. Null when the stored access matches the read made last, else what was stored.
    /// </summary>
    private static async Task<string?> CheckAsync(
        string name,
        Func<ResolvedDatasource, string> folder,
        Func<DatasourceService, bool> stored,
        bool firstReadWritable,
        string[] order)
    {
        using var scene = new MountScene("alpha");
        scene.HoldWriteChecks(folder(scene.Datasource("alpha")));
        var refreshes = new Dictionary<string, Task>(StringComparer.Ordinal);
        var checks = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);
        bool? lastRead = null;
        try
        {
            foreach (string step in order)
            {
                string refresh = step.Split(' ')[0];
                if (step.EndsWith("starts", StringComparison.Ordinal))
                {
                    refreshes[refresh] = Task.Run(() => scene.Datasources.RefreshPermissionsAsync());
                    checks[refresh] = await scene.WaitingWriteChecks.ReadAsync().AsTask().WaitAsync(AnswerWindow);
                }
                else
                {
                    bool writable = lastRead is null ? firstReadWritable : !firstReadWritable;
                    checks[refresh].SetResult(writable);
                    lastRead = writable;
                    await AnswerRereadsAsync(scene, refreshes[refresh], writable);
                }
            }
        }
        finally
        {
            scene.MountAnswers();
            await Record.ExceptionAsync(() => Task.WhenAll(refreshes.Values).WaitAsync(AnswerWindow));
        }

        bool storedWritable = stored(scene.Datasources);
        if (storedWritable == lastRead)
        {
            return null;
        }

        return $"({string.Join(", ", order)}) alpha's {name} folder was {(lastRead == true ? "writable" : "not writable")}"
            + $" when it was read last, but the stored access says {(storedWritable ? "writable" : "not writable")}, so"
            + " the pages show the old write access until the next permission poll";
    }

    /// <summary>
    /// Waits for <paramref name="refresh"/> to end. A check that lost to an overlapping check of the same folder reads
    /// the folder once more before it stores; each such read answers <paramref name="folderNow"/>, the folder as it is now.
    /// </summary>
    internal static async Task AnswerRereadsAsync(MountScene scene, Task refresh, bool folderNow)
    {
        while (await RereadOrEndAsync(scene, refresh) is { } check)
        {
            check.SetResult(folderNow);
        }
    }

    /// <summary>
    /// Waits until <paramref name="refresh"/> ends or reads the folder again because its read lost to a newer one. The
    /// read again is held, unanswered, until the test answers it; null when the refresh ended without one.
    /// </summary>
    internal static async Task<TaskCompletionSource<bool>?> RereadOrEndAsync(MountScene scene, Task refresh)
    {
        Task<bool> reread = scene.WaitingWriteChecks.WaitToReadAsync().AsTask();
        Task ended = await Task.WhenAny(refresh, reread).WaitAsync(AnswerWindow);
        if (ended == refresh)
        {
            await refresh;
            return null;
        }

        return scene.WaitingWriteChecks.TryRead(out TaskCompletionSource<bool>? check) ? check : null;
    }

    [GeneratedRegex(@"ProbeWriteAccess\(_pathResolver, ds\.(?<folder>\w+)\)")]
    internal static partial Regex ProbedFolder();
}
