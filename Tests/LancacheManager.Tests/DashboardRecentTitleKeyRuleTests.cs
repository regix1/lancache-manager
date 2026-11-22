using System.Reflection;
using System.Text.RegularExpressions;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// The Downloads page's recent section groups, partitions and filters downloads by store key, never by title: a game
/// is its key, and two rows of one key with two stored titles are one game. Every query the section builds is
/// compiled through the Npgsql provider without opening a connection, the way DashboardRecentQueryTranslationTests
/// (DashboardRecentGroupingTests.cs) compiles them, and no GROUP BY, PARTITION BY or WHERE clause of any of them may
/// name the title column. The only title term allowed is the keyless-row arm's "no title" test.
/// </summary>
public sealed class DashboardRecentTitleKeyRuleTests
{
    private static readonly Regex KeylessTitleTest = new(@"\w+\.""GameName"" IS NULL", RegexOptions.CultureInvariant);

    [Fact]
    public void NoRecentSectionQueryGroupsOrFiltersByTitle()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=translation_smoke_test")
            .Options;
        using var context = new AppDbContext(options);
        var downloads = context.Downloads.AsNoTracking();
        DashboardBatchService.GroupMemberKey[] identities =
        [
            DashboardBatchService.GroupMemberKey.Of(new Download { Service = "steam", ClientIp = "10.0.0.1", SteamAppId = 730, DepotId = 731, GameName = "Counter-Strike 2" }),
            DashboardBatchService.GroupMemberKey.Of(new Download { Service = "epicgames", ClientIp = "10.0.0.2", EpicAppId = "fortnite", GameName = "Fortnite" }),
            DashboardBatchService.GroupMemberKey.Of(new Download { Service = "wsus", ClientIp = "10.0.0.4" })
        ];

        var queries = new (string Name, IQueryable Query)[]
        {
            ("BuildRecentPickQuery", (IQueryable)Builder("BuildRecentPickQuery").Invoke(null, [downloads])!),
            ("BuildRecentGroupedQuery", (IQueryable)Builder("BuildRecentGroupedQuery").Invoke(null, [downloads])!),
            ("ApplyIdentityFilter", (IQueryable)Builder("ApplyIdentityFilter").Invoke(null, [downloads, identities])!),
            ("BuildGroupMemberQuery", (IQueryable)Builder("BuildGroupMemberQuery").Invoke(null, [downloads, identities, 500])!)
        };
        Assert.NotEmpty(queries);

        var wrong = new List<string>();
        foreach (var (name, query) in queries)
        {
            var sql = query.ToQueryString();
            foreach (var clause in TitleClauses(sql))
                wrong.Add($"{name}: {clause}");
        }

        Assert.True(wrong.Count == 0,
            "the recent section groups, partitions or filters downloads by title beside the store keys: "
            + string.Join("; ", wrong));
    }

    private static MethodInfo Builder(string name) =>
        typeof(DashboardBatchService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"DashboardBatchService no longer has {name}.");

    /// <summary>Each GROUP BY, PARTITION BY or WHERE clause of <paramref name="sql"/> that names the title column.</summary>
    private static IEnumerable<string> TitleClauses(string sql)
    {
        foreach (var line in sql.Split('\n'))
        {
            foreach (var keyword in new[] { "GROUP BY", "PARTITION BY", "WHERE" })
            {
                var at = line.IndexOf(keyword, StringComparison.Ordinal);
                if (at < 0)
                    continue;
                var clause = line[at..];
                if (keyword == "PARTITION BY" && clause.IndexOf("ORDER BY", StringComparison.Ordinal) is > 0 and var end)
                    clause = clause[..end];
                if (KeylessTitleTest.Replace(clause, string.Empty).Contains("\"GameName\"", StringComparison.Ordinal))
                    yield return clause.Trim();
            }
        }
    }
}
