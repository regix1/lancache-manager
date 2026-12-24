using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The main administrator saves and removes the Steam Web API key although the saved Steam login is damaged. The file
/// written in its place belongs to that account, so the change opens the Steam sign-in to nobody else.
/// </summary>
// The shared session is process-wide (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SteamWebApiKeyOverDamagedLoginTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKeyChangeLeavesAFileThatBelongsToTheMainAdministratorAsync(bool save)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        (UserSession owner, Guid memberId) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(installation);
        SteamAuthStorageService storage = installation.Logins.Storage;
        await File.WriteAllTextAsync(storage.GetCredentialsFilePath(), "{");
        using StubHttpMessageHandler steam = new((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse("""{"response":{"apps":[]}}""")));
        var webApi = new SteamWebApiService(
            NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steam), storage);
        SteamApiKeysController controller = installation.Controller<SteamApiKeysController>(owner, webApi);

        Exception? refusal = await Record.ExceptionAsync(async () =>
        {
            // The card offers the key only after its status was read.
            Assert.IsType<OkObjectResult>((await controller.GetStatusAsync()).Result);
            if (save) await controller.SaveKeyAsync(new SaveApiKeyRequest { ApiKey = "placeholder-steam-key" });
            else await controller.RemoveKey();
        });

        Assert.True(refusal is null, $"the key change is refused because of the damaged login file: {refusal?.Message}");
        PersistedSteamAuthData written = JsonSerializer.Deserialize<PersistedSteamAuthData>(
            await File.ReadAllTextAsync(storage.GetCredentialsFilePath()))!;
        Assert.Equal(owner.AccountId, written.OwnerAccountId);
        Assert.Equal(save, written.SteamApiKey is not null);
        var mainAdministrator = new IntegrationCaller(owner.AccountId, Guid.NewGuid(), true, true);
        var member = new IntegrationCaller(memberId, Guid.NewGuid(), true);
        foreach (SteamAuthStorageService store in new[] { storage, installation.Logins.FreshStorage() })
        {
            Assert.True(store.GetIntegrationAccess(mainAdministrator).CanSignIn);
            Assert.False(store.GetIntegrationAccess(member).CanSignIn);
        }
    }
}
