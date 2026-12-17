using LancacheManager.Core.Services;
using static LancacheManager.Tests.StalledLogMountBackgroundReadsTests;

namespace LancacheManager.Tests;

/// <summary>
/// Three permission refreshes can check one folder at the same time, and a check that lost to a newer one reads the
/// folder once more before it stores, which a third check can overtake again. Whatever order the three start, read
/// and read again in, the stored write access is the answer of the read made last, since that is how the folder is now.
/// </summary>
public sealed class ThreeWriteChecksReadOrderTests
{
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(15);

    private static readonly string[] Refreshes = ["first", "second", "third"];

    private static readonly string[] Steps =
        [.. Refreshes.SelectMany(refresh => new[] { $"{refresh} starts", $"{refresh} reads", $"{refresh} reads again" })];

    [Fact]
    public async Task TheFolderReadLastIsTheStoredWriteAccessAsync()
    {
        var members = new (string Property, string Name, Func<ResolvedDatasource, string> Folder, Func<DatasourceService, bool> Stored)[]
        {
            (nameof(ResolvedDatasource.CachePath), "cache", alpha => alpha.CachePath, datasources => datasources.IsCacheWritable("alpha")),
            (nameof(ResolvedDatasource.LogPath), "log", alpha => alpha.LogPath, datasources => datasources.IsLogsWritable("alpha"))
        };

        string source = File.ReadAllText(Path.Combine(
            EndpointAuthorizationHost.FindRepositoryRoot(), "Api", "LancacheManager", "Core", "Services", "System", "DatasourceService.cs"));
        List<string> found = WriteCheckReadOrderTests.ProbedFolder().Matches(source)
            .Select(match => match.Groups["folder"].Value)
            .Distinct()
            .ToList();
        Assert.NotEmpty(found);
        string[] notDriven = found.Except(members.Select(member => member.Property), StringComparer.Ordinal).ToArray();
        Assert.True(
            notDriven.Length == 0,
            $"these folders are probed for write access with no member here to check: {string.Join(", ", notDriven)}");

        List<string[]> orders = KeptEndingPerScheduleTests.Orders(Steps.Length)
            .Select(indexes => indexes.Select(index => Steps[index]).ToArray())
            .Where(order => Refreshes.All(refresh =>
                Array.IndexOf(order, $"{refresh} starts") < Array.IndexOf(order, $"{refresh} reads")
                && Array.IndexOf(order, $"{refresh} reads") < Array.IndexOf(order, $"{refresh} reads again")))
            .ToList();

        var problems = new List<string>();
        foreach ((string Property, string Name, Func<ResolvedDatasource, string> Folder, Func<DatasourceService, bool> Stored) member in members)
        {
            for (int index = 0; index < orders.Count; index++)
            {
                // Every read flips the folder, so which way the first read answers only mirrors the case; alternating
                // it still covers a change each way.
                string? problem = await CheckAsync(member.Name, member.Folder, member.Stored, index % 2 == 0, orders[index]);
                if (problem is not null)
                {
                    problems.Add(problem);
                }
            }
        }

        Assert.True(
            problems.Count == 0,
            $"{problems.Count} of {orders.Count * members.Length} cases stored an older read:\n"
            + string.Join("\n", problems.Take(6)));
    }

    /// <summary>
    /// Runs three permission refreshes whose checks of alpha's <paramref name="name"/> folder each wait before reading
    /// it, in <paramref name="order"/>. The first read made answers <paramref name="firstReadWritable"/> and each later
    /// one the opposite of the read before it. A refresh whose read lost reads again only at its "reads again" step.
    /// Null when the stored access matches the read made last, else what was stored.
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
        var rereads = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);
        bool? lastRead = null;
        try
        {
            foreach (string step in order)
            {
                string refresh = step.Split(' ')[0];
                bool folderNow = lastRead is null ? firstReadWritable : !lastRead.Value;
                if (step.EndsWith(" starts", StringComparison.Ordinal))
                {
                    refreshes[refresh] = Task.Run(() => scene.Datasources.RefreshPermissionsAsync());
                    checks[refresh] = await scene.WaitingWriteChecks.ReadAsync().AsTask().WaitAsync(AnswerWindow);
                }
                else if (step.EndsWith(" reads", StringComparison.Ordinal))
                {
                    checks[refresh].SetResult(folderNow);
                    lastRead = folderNow;
                    TaskCompletionSource<bool>? reread = await WriteCheckReadOrderTests.RereadOrEndAsync(scene, refreshes[refresh]);
                    if (reread is not null)
                    {
                        rereads[refresh] = reread;
                    }
                }
                else if (rereads.Remove(refresh, out TaskCompletionSource<bool>? reread))
                {
                    reread.SetResult(folderNow);
                    lastRead = folderNow;
                    await WriteCheckReadOrderTests.AnswerRereadsAsync(scene, refreshes[refresh], folderNow);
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
}
