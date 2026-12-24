using LancacheManager.Core.Services;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A lifted ban no longer keeps the user out, so it must not stop a new ban either.
/// A ban that still runs is not stored a second time.
/// </summary>
public sealed class PrefillBanStoredOnceTests
{
    private const string Username = "banned-player";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUserWhoseBanWasLiftedCanBeBannedAgainAndARunningBanIsStoredOnceAsync(bool byUsername)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        var sessions = new PrefillSessionService(database.Factory, NullLogger<PrefillSessionService>.Instance);
        Guid userId = Guid.NewGuid();

        Task<BannedPrefillUser> BanAsync(string reason) => byUsername
            ? sessions.BanUserAsync(Username, reason)
            : sessions.BanByUserIdAsync(userId, reason);
        Task<bool> IsRefusedAsync() => byUsername
            ? sessions.IsUsernameBannedAsync(Username)
            : sessions.IsUserIdBannedAsync(userId);

        BannedPrefillUser first = await BanAsync("first ban");
        await sessions.LiftBanAsync(first.Id);
        Assert.False(await IsRefusedAsync(), "a lifted ban still refuses the user");

        await BanAsync("second ban");

        Assert.True(await IsRefusedAsync(), "the user still gets in after the second ban");
        BannedPrefillUser active = Assert.Single(await sessions.GetActiveBansAsync());
        Assert.Equal("second ban", active.BanReason);
        Assert.Equal(byUsername ? Username : null, active.Username);
        Assert.Equal(byUsername ? null : userId, active.BannedUserId);

        await BanAsync("third ban");

        Assert.Equal(2, (await sessions.GetAllBansAsync()).Count);
        Assert.Equal(active.Id, Assert.Single(await sessions.GetActiveBansAsync()).Id);
    }
}
