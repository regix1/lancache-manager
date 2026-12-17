using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The prefill session list filters by a status or platform word. A filter that names no single declared
/// member (a number, or a comma list) is not a filter the list knows, so it lists every session, as an unknown
/// word does, instead of filtering on an undeclared value or on the members' combined value.
/// </summary>
public sealed class PrefillSessionListFilterWordTests
{
    [Theory]
    [InlineData("status", "9")]
    [InlineData("status", "Active,Orphaned")]
    [InlineData("platform", "7")]
    [InlineData("platform", "Epic,BattleNet")]
    public async Task AFilterThatNamesNoSingleMemberListsEverySessionAsync(string filter, string word)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prefill_session_filters_{Guid.NewGuid():N}").Options;
        await using (var context = new AppDbContext(options))
        {
            context.PrefillSessions.AddRange(
                Session("steamdaemon00001", PrefillPlatform.Steam, PrefillSessionStatus.Active),
                Session("riotdaemon000001", PrefillPlatform.Riot, PrefillSessionStatus.Cleaned));
            await context.SaveChangesAsync();
        }

        var sessions = new PrefillSessionService(new TestDbContextFactory(options), NullLogger<PrefillSessionService>.Instance);
        (List<PrefillSession> listed, int totalCount) = filter == "status"
            ? await sessions.GetSessionsAsync(null, statusFilter: word)
            : await sessions.GetSessionsAsync(null, platformFilter: word);

        Assert.True(totalCount == 2,
            $"the {filter} filter '{word}' names no single {filter}, yet the list answered {totalCount} of 2 sessions ({string.Join(", ", listed.Select(s => s.SessionId))})");
    }

    private static PrefillSession Session(string id, PrefillPlatform platform, PrefillSessionStatus status) => new()
    {
        SessionId = id,
        CreatedBySessionId = Guid.NewGuid(),
        Platform = platform,
        Status = status,
        CreatedAtUtc = DateTime.UtcNow,
        ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
    };
}
