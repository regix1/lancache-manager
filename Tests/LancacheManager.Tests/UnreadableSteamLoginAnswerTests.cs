using System.Text.Json;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Middleware;

namespace LancacheManager.Tests;

/// <summary>
/// While the saved Steam login cannot be read, a depot import that needs no Steam sign-in still runs to its end, and
/// another account can neither sign in nor out over a damaged login, which stays as it is.
/// </summary>
// The depot fixture holds the image fetch's process-wide execution lock for each test's lifetime.
[Collection(nameof(GameImageExecutionLockCollection))]
public sealed class UnreadableSteamLoginAnswerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADepotImportRunsToItsEndAndShowsNoSignInAsync(bool damaged)
    {
        await using DepotImportTests.Fixture fixture = await DepotImportTests.Fixture.CreateAsync();
        string login = ((SteamAuthStorageService)CacheScanGateHarness.GetField(fixture.State, "_steamAuthStorage")!)
            .GetCredentialsFilePath();
        // A folder in place of the login file refuses each read of it with an access error.
        if (damaged) await File.WriteAllTextAsync(login, "{");
        else Directory.CreateDirectory(login);
        await fixture.SeedAsync();

        bool imported = await fixture.Service.ImportFromGitHubAsync();

        Assert.True(imported, "a GitHub depot import failed because of a Steam login it does not need");
        JsonElement started = Assert.Single(fixture.Events.Snapshots, sent => sent.Event == "DepotMappingStarted").Content;
        JsonElement ended = Assert.Single(fixture.Events.Snapshots, sent => sent.Event == "DepotMappingComplete").Content;
        Assert.True(ended.GetProperty("Success").GetBoolean());
        Assert.All([started, ended], sent => Assert.False(sent.GetProperty("IsLoggedOn").GetBoolean()));
    }

    [Fact]
    public async Task ADamagedLoginRefusesAnotherAccountsSignInAndSignOutAndStaysOnTheDiskAsync()
    {
        using var logins = new IntegrationFixture();
        string login = logins.Storage.GetCredentialsFilePath();
        await File.WriteAllTextAsync(login, "{");

        Exception?[] refusals =
        [
            await Record.ExceptionAsync(() => logins.Storage.BeginIntegrationLoginAsync(logins.Owner, recover: true)),
            await Record.ExceptionAsync(() => logins.Storage.BeginIntegrationReleaseAsync(logins.Owner))
        ];

        Assert.All(refusals, refusal => Assert.Equal(
            "errors.integration.reauthenticationRequired",
            Assert.IsType<ConflictException>(refusal).StageKey));
        Assert.Equal("{", await File.ReadAllTextAsync(login));
    }
}
