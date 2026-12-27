using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace LancacheManager.Tests;

/// <summary>
/// The account dialog saves a person's own account in two requests, the name first and the password second. It learns
/// from the account list whether there is a password to change.
/// </summary>
// The host and the scene touch the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class OwnPasswordFromThePageTests
{
    private const string NewPassword = "Nv6!tqB3zdWx";

    /// <summary>
    /// The browser gets a new session cookie with the new password. It keeps the antiforgery token it has, and that
    /// token still has to let its next change through.
    /// </summary>
    [Fact]
    public async Task ABrowserThatChangedItsPasswordGoesOnWithTheTokenItHasAsync()
    {
        using var host = new EndpointAuthorizationHost();
        using HttpClient isolationClient = host.Application.CreateClient();
        await host.AssertIsolationAsync(isolationClient);
        // The first account of the host is the main administrator, who does not use this dialog.
        await host.NewAccountAsync();
        (string username, string password) = await host.NewAccountAsync();
        using HttpClient browser = await AccountPasswordTests.SignedInClientAsync(host, username, password);

        await RenameAsync(browser, username, username + "-a");
        using HttpResponseMessage changed = await browser.PostAsJsonAsync(
            "/api/auth/password", new ChangePasswordRequest { CurrentPassword = password, NewPassword = NewPassword });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        await RenameAsync(browser, username + "-a", username + "-b");

        using HttpClient elsewhere = await AccountPasswordTests.SignedInClientAsync(host, username + "-b", NewPassword);
    }

    /// <summary>
    /// Every member reads the list of accounts, so whether somebody else signs in without a password is not on it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyThePersonsOwnAccountTellsWhetherItHasAPasswordAsync(bool hasPassword)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount person = SignInModeScene.Account(Guid.NewGuid(), "person", SessionType.User, mainAdmin: false);
        person.PasswordHash = hasPassword ? "seeded" : string.Empty;
        UserAccount other = SignInModeScene.Account(Guid.NewGuid(), "other", SessionType.User, mainAdmin: false);
        await scene.SeedAsync(person, other);
        UserSession session = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), person)).Session;
        AccountsController accounts = scene.Controller<AccountsController>(session);

        List<AccountResponse> listed = Assert.IsType<List<AccountResponse>>(
            Assert.IsType<OkObjectResult>((await accounts.GetAccountsAsync()).Result).Value);
        AccountResponse renamed = Assert.IsType<AccountResponse>(Assert.IsType<OkObjectResult>(
            (await accounts.EditAccountAsync(person.Id, new EditAccountRequest { Username = "renamed" })).Result).Value);

        Assert.Equal(hasPassword, listed.Single(account => account.Id == person.Id).HasPassword);
        Assert.Null(listed.Single(account => account.Id == other.Id).HasPassword);
        Assert.Equal(hasPassword, renamed.HasPassword);
    }

    /// <summary>Renames the account the way the page does: from the version it last read.</summary>
    private static async Task RenameAsync(HttpClient browser, string from, string to)
    {
        List<JsonElement> listed = Assert.IsType<List<JsonElement>>(await browser.GetFromJsonAsync<List<JsonElement>>("/api/accounts"));
        JsonElement own = listed.Single(account => account.GetProperty("username").GetString() == from);
        Assert.True(own.GetProperty("hasPassword").GetBoolean());
        using HttpResponseMessage renamed = await browser.PutAsJsonAsync(
            $"/api/accounts/{own.GetProperty("id").GetGuid()}",
            new EditAccountRequest { Username = to, ExpectedFingerprint = own.GetProperty("fingerprint").GetString() });
        Assert.True(renamed.StatusCode == HttpStatusCode.OK,
            $"renaming {from} to {to} was answered {(int)renamed.StatusCode}: {await renamed.Content.ReadAsStringAsync()}");
    }
}
