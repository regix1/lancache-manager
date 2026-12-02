using LancacheManager.Controllers;
using LancacheManager.Middleware;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// When <c>api_key.txt</c> cannot be saved during key rotation, <c>RegenerateApiKey</c> refuses with 503
/// <c>management.auth.errors.keySaveFailed</c> before replacing <c>_apiKey</c> in memory, so the controller keeps
/// every signed-in session, keeps every account, records no rotation audit entry, and agrees with a restarted process
/// that still reads the original key from disk.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ApiKeyRegenerateSaveFailureTests
{
    [Fact]
    public async Task RegenerateApiKey_WhenKeyFileSaveFails_RefusesWithoutChangingInMemoryKeyOrEndingSessionsAsync()
    {
        await using var installation = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        var owner = SignInModeScene.Account(
            installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
        var member = SignInModeScene.Account(
            installation.Logins.Other.AccountId!.Value, "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);

        var oldKey = installation.ApiKey.GetApiKey();
        var (ownerToken, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
        var (memberToken, _) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), member);

        var keyPath = Path.Combine(installation.Root, "api-key.txt");
        var tempBlocker = keyPath + ".tmp";
        var savedBytes = await File.ReadAllBytesAsync(keyPath);
        // Deterministic filesystem write failure without chmod or open handles: place directories at both the
        // target path and its `.tmp` staging path while `RegenerateApiKeyAsync` runs, then restore the original
        // key file bytes before checking what a restarted process reads.
        File.Delete(keyPath);
        Directory.CreateDirectory(keyPath);
        Directory.CreateDirectory(tempBlocker);

        var request = new DefaultHttpContext { RequestServices = installation.App };
        request.Items["Session"] = ownerSession;
        var controller = new ApiKeysController(
            installation.Database.Factory,
            installation.ApiKey,
            steamKit2Service: null!,
            xboxCatalogMappingService: null!,
            epicMappingService: null!,
            installation.Logins.Storage,
            installation.Logins.Xbox,
            installation.Logins.Epic,
            installation.State,
            installation.Sessions,
            installation.App.GetRequiredService<IdentityAuditService>(),
            installation.App.GetRequiredService<IConfiguration>(),
            new AuthenticationHelper(installation.ApiKey, NullLogger<AuthenticationHelper>.Instance),
            NullLogger<ApiKeysController>.Instance,
            installation.Access)
        {
            ControllerContext = new ControllerContext { HttpContext = request }
        };

        Exception? thrown;
        IActionResult? answer = null;
        try
        {
            thrown = await Record.ExceptionAsync(async () => answer = await controller.RegenerateApiKeyAsync());
        }
        finally
        {
            if (Directory.Exists(tempBlocker))
            {
                Directory.Delete(tempBlocker, recursive: true);
            }
            if (Directory.Exists(keyPath))
            {
                Directory.Delete(keyPath, recursive: true);
                await File.WriteAllBytesAsync(keyPath, savedBytes);
            }
        }

        var inMemoryAfterFailure = installation.ApiKey.GetApiKey();
        await using var restarted = installation.Restart(new Dictionary<string, string?>());
        var keyAfterRestart = restarted.ApiKey.GetApiKey();
        var ownerStillSignedIn = await installation.Sessions.ValidateSessionAsync(ownerToken) is not null;
        var memberStillSignedIn = await installation.Sessions.ValidateSessionAsync(memberToken) is not null;

        await using var db = await installation.Database.Factory.CreateDbContextAsync();
        var memberStillExists = await db.UserAccounts.AnyAsync(a => a.Id == member.Id);
        var rotationAudited = await db.IdentityAuditEntries.AnyAsync(e => e.Event == IdentityAuditEvent.ApiKeyRotated);

        var failures = new List<string>();
        if (thrown is not ServiceUnavailableException { StageKey: "management.auth.errors.keySaveFailed" })
        {
            var observed = thrown is not null
                ? $"threw {thrown.GetType().Name} (StageKey={(thrown as ApiException)?.StageKey ?? "none"})"
                : $"returned {(answer as ObjectResult)?.StatusCode ?? 200} ({answer?.GetType().Name ?? "null"})";
            failures.Add($"expected ServiceUnavailableException(management.auth.errors.keySaveFailed), got {observed}");
        }
        if (inMemoryAfterFailure != oldKey)
        {
            failures.Add("in-memory key changed even though saving api-key.txt failed, disagreeing with disk on restart");
        }
        if (keyAfterRestart != oldKey)
        {
            failures.Add("key on disk changed despite write failure");
        }
        if (!ownerStillSignedIn || !memberStillSignedIn)
        {
            failures.Add($"sessions were revoked on failed save (ownerLive={ownerStillSignedIn}, memberLive={memberStillSignedIn})");
        }
        if (!memberStillExists)
        {
            failures.Add("non-owner account was deleted on failed save");
        }
        if (rotationAudited)
        {
            failures.Add("ApiKeyRotated audit entry was recorded on failed save");
        }

        Assert.True(failures.Count == 0,
            "failed API key save during rotation reported success and mutated live auth state: "
            + string.Join("; ", failures));
    }
}
