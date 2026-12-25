using System.Net;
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

    // The key changes while Steam answers the last question of a check, whichever result the check ends with. Afterward
    // Steam's keyless address is down, and it takes the new key unless it took the old one, so a kept result of the old
    // key never looks like the state after the change.
    [Theory]
    [InlineData(SteamWebApiService.SteamApiVersion.V2Active, true)]
    [InlineData(SteamWebApiService.SteamApiVersion.V2Active, false)]
    [InlineData(SteamWebApiService.SteamApiVersion.V1WithKey, true)]
    [InlineData(SteamWebApiService.SteamApiVersion.V1WithKey, false)]
    [InlineData(SteamWebApiService.SteamApiVersion.BothFailed, true)]
    [InlineData(SteamWebApiService.SteamApiVersion.BothFailed, false)]
    [InlineData(SteamWebApiService.SteamApiVersion.V1NoKey, true)]
    public async Task AKeyChangedDuringACheck_CountsForTheNextStatusAsync(SteamWebApiService.SteamApiVersion checkedAs, bool save)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        string? before = checkedAs == SteamWebApiService.SteamApiVersion.V1NoKey ? null : "api-key";
        fixture.Storage.SetSteamApiKey(before, fixture.Owner);
        string? goodKey = checkedAs == SteamWebApiService.SteamApiVersion.V1WithKey ? "api-key" : null;
        SteamWebApiService webApi = null!;
        bool changed = false;
        using StubHttpMessageHandler steam = new((request, _) =>
        {
            bool keyless = request.RequestUri!.AbsolutePath.EndsWith("/v2/", StringComparison.Ordinal);
            bool answers = keyless
                ? !changed && checkedAs == SteamWebApiService.SteamApiVersion.V2Active
                : goodKey is not null && request.RequestUri.Query.Contains($"key={goodKey}&", StringComparison.Ordinal);
            bool lastQuestion = !keyless || answers || before is null;
            if (lastQuestion && !changed)
            {
                changed = true;
                goodKey = goodKey is null ? "new-key" : null;
                if (save) webApi.SaveApiKey("new-key", accountId: fixture.Owner);
                else webApi.RemoveApiKey(fixture.Owner);
            }
            return Task.FromResult(answers
                ? StubHttpMessageHandler.JsonResponse("""{"applist":{},"response":{}}""")
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        webApi = new SteamWebApiService(
            NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steam), fixture.Storage);

        DateTime started = DateTime.UtcNow;
        SteamWebApiService.ApiStatus during = await webApi.GetApiStatusAsync();
        SteamWebApiService.ApiStatus next = await webApi.GetApiStatusAsync();

        Assert.Equal(checkedAs, during.Version);
        Assert.InRange(during.LastChecked, started, DateTime.UtcNow);
        SteamWebApiService.SteamApiVersion expected = !save ? SteamWebApiService.SteamApiVersion.V1NoKey
            : goodKey is null ? SteamWebApiService.SteamApiVersion.BothFailed
            : SteamWebApiService.SteamApiVersion.V1WithKey;
        Assert.Equal((expected, save), (next.Version, next.HasApiKey));
    }

    // Steam's keyless address is down and it takes only the old key, so the known status is wrong after the change.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAKeyChange_TheNextStatusAsksSteamAgainAsync(bool save)
    {
        using var fixture = new SteamSessionPolicyTests.Fixture();
        fixture.Storage.SetSteamApiKey("api-key", fixture.Owner);
        int questions = 0;
        using StubHttpMessageHandler steam = new((request, _) =>
        {
            questions++;
            return Task.FromResult(request.RequestUri!.Query.Contains("key=api-key&", StringComparison.Ordinal)
                ? StubHttpMessageHandler.JsonResponse("""{"response":{}}""")
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        var webApi = new SteamWebApiService(
            NullLogger<SteamWebApiService>.Instance, new SingleHandlerHttpClients(steam), fixture.Storage);
        await webApi.GetApiStatusAsync();
        int asked = questions;
        SteamWebApiService.ApiStatus known = await webApi.GetApiStatusAsync();
        Assert.Equal((SteamWebApiService.SteamApiVersion.V1WithKey, asked), (known.Version, questions));

        if (save) webApi.SaveApiKey("new-key", accountId: fixture.Owner);
        else webApi.RemoveApiKey(fixture.Owner);
        SteamWebApiService.ApiStatus next = await webApi.GetApiStatusAsync();

        Assert.True(questions > asked, "the status after the key change is the known one, and Steam was not asked");
        SteamWebApiService.SteamApiVersion expected = save
            ? SteamWebApiService.SteamApiVersion.BothFailed
            : SteamWebApiService.SteamApiVersion.V1NoKey;
        Assert.Equal((expected, save), (next.Version, next.HasApiKey));
    }
}
