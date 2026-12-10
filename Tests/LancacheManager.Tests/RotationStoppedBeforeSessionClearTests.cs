using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace LancacheManager.Tests;

/// <summary>
/// A key rotation saves the new key before it ends the sessions opened against the old one. A process that
/// stops between the two must leave the session clear to the next start, as a start that makes a first key
/// does; a rotation that finishes leaves nothing for the next start to clear.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RotationStoppedBeforeSessionClearTests
{
    [Fact]
    public void ARotationThatStopsBeforeItsSessionClear_LeavesTheClearToTheNextStart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"lm-rotation-stop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var keyPath = Path.Combine(root, "api_key.txt");
            var first = KeyService(keyPath);
            first.GetApiKey();
            // The start that made the first key finished its session clear.
            first.MarkOldSessionsCleared(first.GetApiKey());

            // The rotation saves its key, and the process stops before the sessions are cleared.
            first.RegenerateApiKey();

            var next = KeyService(keyPath);
            next.GetApiKey();
            Assert.True(
                next.WasNewKeyGenerated,
                "the start after a rotation that stopped before its session clear does not clear the sessions, so every "
                + "session signed in under the old key keeps signing in");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ARotationThatEndsEverySession_LeavesNothingForTheNextStartAsync()
    {
        await using var installation = await SignInModeScene.SignedInInstallationAsync();
        var owner = SignInModeScene.Account(installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        installation.ApiKey.GetApiKey();
        // The start that made the first key finished its session clear.
        installation.ApiKey.MarkOldSessionsCleared(installation.ApiKey.GetApiKey());

        await installation.Rotation(ownerSession).RegenerateApiKeyAsync();

        Assert.False(
            await installation.NextStartClearsSessionsAsync(),
            "a rotation that ended every session still leaves the next start to clear them, so that start signs out "
            + "everyone who signed in with the new key");
    }

    private static ApiKeyService KeyService(string keyPath)
        => StateTestMethods.NewApiKeyService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:ApiKeyPath"] = keyPath })
                .Build());
}
