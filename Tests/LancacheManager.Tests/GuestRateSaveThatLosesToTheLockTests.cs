using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace LancacheManager.Tests;

/// <summary>
/// A guest picks a refresh rate while an admin locks that guest's rate. The admin's lock commits after the guest's
/// save passed its lock check, so the guest's write changes nothing and the server keeps the admin's locked rate.
/// The guest's window takes a success answer as its pick being stored and keeps polling at it, so the answer has to
/// be the same refusal the lock check gives.
/// </summary>
public sealed class GuestRateSaveThatLosesToTheLockTests
{
    [Fact]
    public async Task ARateSaveThatTheAdminsLockOutranIsRefusedAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sessionId = await GuestRateLockRaceTests.SeedGuestAsync(database);
        using var race = new GuestRateLockRaceTests();
        var controller = race.Controller(database.Factory, sessionId,
            () => GuestRateLockRaceTests.LockAsync(database, sessionId, CancellationToken.None));

        var answer = await controller.UpdatePreferenceAsync("refreshRate", JsonSerializer.SerializeToElement("LIVE"));

        Assert.True(answer is ForbidResult || (answer as IStatusCodeActionResult)?.StatusCode == StatusCodes.Status403Forbidden,
            $"the guest's LIVE save lost to the admin's lock, which keeps SLOW stored, and was answered {answer.GetType().Name}, "
            + "so the guest's window keeps polling at LIVE with its selector locked");
    }
}
