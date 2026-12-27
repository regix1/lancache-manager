using System.Text.Json;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A key rotation signs the Epic and Xbox processes out, then clears their stored logins itself. When a process
/// sign-out fails on its own file write while the rotation's clear right after succeeds, the process must still read
/// signed out, and the answer must carry a key both shipped languages translate, since the process kept its stored
/// login. Each process whose signed-in state a caller can read is run; the processes not under test sign out cleanly.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RotationProcessSignOutFailureTests
{
    private enum Integration
    {
        Epic,
        Xbox
    }

    [Fact]
    public async Task ARotationWhoseProcessSignOutFailsOnItsFileWrite_DoesNotLeaveThatProcessSignedInUnderACleanAnswerAsync()
    {
        var wrong = new List<string>();
        var checkedIntegrations = 0;
        foreach (var integration in Enum.GetValues<Integration>())
        {
            await using var installation = await SignInModeScene.SignedInInstallationAsync();
            var owner = SignInModeScene.Account(installation.Logins.Owner.AccountId!.Value, "owner", SessionType.Admin, mainAdmin: true);
            await installation.SeedAsync(owner);
            var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);

            // The process's own login store, whose file delete fails once the process is signed in.
            var root = Path.Combine(Path.GetTempPath(), $"lcm-rotation-process-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var paths = new AuthCredentialFormatTests.TempDirPathResolver(root);
                var encryption = new SecureStateEncryptionService(
                    DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys"))),
                    new ApiKeyService(NullLogger<ApiKeyService>.Instance, new ConfigurationBuilder().Build(), paths),
                    NullLogger<SecureStateEncryptionService>.Instance);

                IActionResult answer;
                bool signedInBefore;
                bool signedInAfter;
                if (integration == Integration.Epic)
                {
                    var storage = new EpicStorageRefusingDeletes(paths, encryption);
                    storage.SaveAuthData(new EpicAuthData { RefreshToken = "epic", AccountId = "epic-account" });
                    var epic = installation.Processes.EpicOver(storage);
                    StateTestMethods.SignIn(epic);
                    signedInBefore = epic.IsAuthenticated;
                    storage.DeleteFailure = new IOException("Injected delete failure");
                    answer = await installation.Rotation(ownerSession, epicMapping: epic).RegenerateApiKeyAsync();
                    signedInAfter = epic.IsAuthenticated;
                }
                else
                {
                    var storage = new XboxStorageRefusingDeletes(paths, encryption);
                    storage.SaveAuthData(new XboxAuthData { RefreshToken = "xbox", DeviceKeyPkcs8 = "device-key" });
                    var xbox = installation.Processes.XboxOver(storage);
                    StateTestMethods.SignIn(xbox);
                    signedInBefore = xbox.IsAuthenticated;
                    storage.DeleteFailure = new IOException("Injected delete failure");
                    answer = await installation.Rotation(ownerSession, xboxMapping: xbox).RegenerateApiKeyAsync();
                    signedInAfter = xbox.IsAuthenticated;
                }

                Assert.True(signedInBefore, $"{integration}: the process was not signed in, so the test proves nothing");
                checkedIntegrations++;
                if (answer is not OkObjectResult { Value: var body })
                {
                    wrong.Add($"{integration}: the rotation was answered {(answer as ObjectResult)?.StatusCode}");
                    continue;
                }
                if (signedInAfter)
                {
                    wrong.Add($"{integration}: the process is still signed in after the rotation, so it keeps using the old account until a restart");
                }
                if (!RotationKeptAccountsNoticeTests.TranslatedKeysIn(body).Any())
                {
                    wrong.Add($"{integration}: the answer "
                        + JsonSerializer.Serialize(body, JsonSerializerOptions.Web)
                        + " carries no translated key, so the owner is told every login was cleared while the process kept its stored login");
                }
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        Assert.True(checkedIntegrations > 0, "no process was checked, so the test proves nothing");
        Assert.True(wrong.Count == 0, "a key rotation whose process sign-out fails on its file write: " + string.Join("; ", wrong));
    }

    internal sealed class EpicStorageRefusingDeletes(IPathResolver paths, SecureStateEncryptionService encryption)
        : EpicAuthStorageService(NullLogger<EpicAuthStorageService>.Instance, paths, encryption)
    {
        public Exception? DeleteFailure { get; set; }

        protected override void DeleteFile(string path)
        {
            if (DeleteFailure is { } failure) throw failure;
            base.DeleteFile(path);
        }
    }

    internal sealed class XboxStorageRefusingDeletes(IPathResolver paths, SecureStateEncryptionService encryption)
        : XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption)
    {
        public Exception? DeleteFailure { get; set; }

        protected override void DeleteFile(string path)
        {
            if (DeleteFailure is { } failure) throw failure;
            base.DeleteFile(path);
        }
    }
}
