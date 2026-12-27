using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A key save first records that the sessions from before the new key still have to be ended, and the session
/// clear that follows removes that record; a process that stops in between leaves the clear to the next start.
/// A key save that fails changes no key, so it must leave the next start clearing sessions only when a clear was
/// already due. A second key saved while a rotation runs belongs to sessions that rotation's clear may not have
/// ended, so that rotation's finish must leave their clear to the next start, in every order of the second key
/// save against the rotation.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class PendingSessionClearAcrossRotationsTests
{
    private enum SecondKeySave
    {
        BeforeTheRotation,
        WhileTheRotationEndsSessions,
        AfterTheRotation
    }

    private static readonly TimeSpan HoldWindow = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AKeySaveThatFails_LeavesTheNextStartClearingSessionsOnlyWhenAClearWasDueAsync()
    {
        var wrong = new List<string>();
        foreach (var clearDue in new[] { false, true })
        {
            await using var installation = await SignInModeScene.SignedInInstallationAsync();
            var (_, ownerSession) = await KeySaveFailureKeepsGameLoginsTests.OwnerSessionAsync(installation);
            // The first start's key leaves its session clear due; a rotation that ends every session leaves none.
            installation.ApiKey.GetApiKey();
            if (!clearDue)
                Assert.IsType<OkObjectResult>(await installation.Rotation(ownerSession).RegenerateApiKeyAsync());

            // A folder where the new key is staged makes the save fail every time, with no open handle or chmod.
            var staging = Path.Combine(installation.Root, "api-key.txt.tmp");
            Directory.CreateDirectory(staging);
            Exception? thrown;
            try
            {
                thrown = Record.Exception(() => installation.ApiKey.RegenerateApiKey());
            }
            finally
            {
                Directory.Delete(staging, recursive: true);
            }
            // A save that did not fail proves nothing here.
            Assert.IsType<ServiceUnavailableException>(thrown);

            if (await installation.NextStartClearsSessionsAsync() != clearDue)
            {
                wrong.Add(clearDue
                    ? "with a session clear already due, the next start no longer clears the sessions"
                    : "with no session clear due, the next start signs every person out and prints the full key, "
                        + "though the failed save left the same key in place");
            }
        }

        Assert.True(wrong.Count == 0, "a key rotation whose key save fails: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task ARotationFinishingAfterASecondKeySave_LeavesThatKeysSessionClearToTheNextStartAsync()
    {
        var wrong = new List<string>();
        foreach (var order in Enum.GetValues<SecondKeySave>())
        {
            await using var installation = await SignInModeScene.SignedInInstallationAsync();
            var (_, ownerSession) = await KeySaveFailureKeepsGameLoginsTests.OwnerSessionAsync(installation);
            installation.ApiKey.GetApiKey();

            // The second key save is a rotation that saved its key and stopped before it ended any session.
            if (order == SecondKeySave.BeforeTheRotation)
                installation.ApiKey.RegenerateApiKey();

            // The rotation's session clear looks up the prefill daemons after its session delete; that lookup is
            // held so the second key save can land between the rotation's clear and its finish.
            var rotation = installation.Rotation(ownerSession);
            var daemons = new AutoShareOverlappingStartsTests.HeldDaemonLookup(steam: null!)
            {
                Hold = order == SecondKeySave.WhileTheRotationEndsSessions
            };
            // The rest of what the rotation finds through its request: the recovery it closes and the login stores it clears.
            await using ServiceProvider services = new ServiceCollection()
                .AddSingleton(installation.App.GetRequiredService<AccountClaimWindow>())
                .AddSingleton(installation.App.GetRequiredService<SteamAuthStorageService>())
                .AddSingleton(installation.Logins.Epic)
                .AddSingleton(installation.Logins.Xbox)
                .AddTransient<EpicPrefillDaemonService>(_ => daemons.GetService<EpicPrefillDaemonService>()!)
                .BuildServiceProvider();
            rotation.ControllerContext.HttpContext.RequestServices = services;
            var rotating = Task.Run(rotation.RegenerateApiKeyAsync);
            if (order == SecondKeySave.WhileTheRotationEndsSessions)
            {
                await daemons.Held.Task.WaitAsync(HoldWindow);
                installation.ApiKey.RegenerateApiKey();
                daemons.Release.Set();
            }
            var answer = await rotating;
            if (order == SecondKeySave.AfterTheRotation)
                installation.ApiKey.RegenerateApiKey();

            if (answer is not OkObjectResult)
            {
                wrong.Add($"{order}: the rotation was answered {(answer as ObjectResult)?.StatusCode}");
                continue;
            }
            // Only a key saved after the rotation's key has sessions the rotation's clear did not cover.
            var clearDue = order != SecondKeySave.BeforeTheRotation;
            if (await installation.NextStartClearsSessionsAsync() != clearDue)
            {
                wrong.Add(clearDue
                    ? $"{order}: the next start does not clear the sessions from before the second key, so a person "
                        + "signed in under the replaced key stays signed in after the process stops"
                    : $"{order}: the next start clears sessions though the rotation ended every session under the saved key");
            }
        }

        Assert.True(wrong.Count == 0, "a second key save beside a key rotation: " + string.Join("; ", wrong));
    }
}
