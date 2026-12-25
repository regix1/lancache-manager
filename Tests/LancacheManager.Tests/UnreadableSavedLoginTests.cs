using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Base;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A saved Steam, Epic or Xbox login that cannot be read takes away that one sign-in and nothing else: the app still
/// starts, the settings every page loads with are answered, the API key can be changed, and the sign-in works again
/// once the login can be read, without a restart.
///
/// A folder in place of the login file refuses each read of it with an access error, on each system and for each user,
/// as a login folder the app may not enter does.
/// </summary>
// A key change ends every session, which touches the process-wide shared session (SessionService.cs:45).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class UnreadableSavedLoginTests
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);

    private static readonly (string Name, Action<string> Spoil)[] Faults =
    [
        ("refused", path => Directory.CreateDirectory(path)),
        ("damaged", path => File.WriteAllText(path, "{"))
    ];

    [Fact]
    public async Task AnUnreadableSavedLoginStopsNothingButItsOwnSignInAsync()
    {
        List<Type> services = typeof(ConfigurableScheduledService).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(ConfigurableScheduledService))
                && type.GetConstructors().SelectMany(constructor => constructor.GetParameters())
                    .Any(parameter => IsLoginStore(parameter.ParameterType)))
            .ToList();
        Assert.NotEmpty(services);

        var broken = new List<string>();
        foreach ((string fault, Action<string> spoil) in Faults)
        {
            foreach (Type service in services)
            {
                if (await StartAsync(service, spoil) is { } stopped)
                    broken.Add($"the app does not start with a {fault} login of {service.Name}: {stopped.GetBaseException().Message}");
            }

            if (await ReadSettingsAsync(spoil) is { } unanswered)
                broken.Add($"GET /api/system/config fails with a {fault} Steam login: {unanswered.Message}");

            foreach (string store in new[] { "Steam", "Epic", "Xbox" })
            {
                if (await ChangeApiKeyAsync(store, spoil) is { } kept)
                    broken.Add($"the API key cannot be changed with a {fault} {store} login: {kept.Message}");
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }

    [Fact]
    public async Task EpicAnswersAgainAfterARunThatCouldNotReadTheLoginAsync()
    {
        (string Name, Func<EpicSignInMappingTests.Rig, CancellationToken, Task> Run)[] actions =
        [
            ("sign-in", (rig, _) => rig.SignInAsync()),
            ("sign-out", (rig, _) => rig.Service.LogoutAsync()),
            ("catalog refresh", RefreshAsync)
        ];

        var stuck = new List<string>();
        foreach ((string action, Func<EpicSignInMappingTests.Rig, CancellationToken, Task> run) in actions)
        {
            // The folder opens again before the action, or only after it.
            foreach (bool readable in new[] { true, false })
            {
                using var rig = new EpicSignInMappingTests.Rig();
                using var stop = new CancellationTokenSource();
                string login = rig.Fixture.Epic.GetCredentialsFilePath();
                Directory.CreateDirectory(login);
                await (Task)DepotImportTests.Invoke(rig.Service, "InitializeAsync", stop.Token)!;
                await RefreshAsync(rig, stop.Token).WaitAsync(AnswerLimit);
                if (readable) Directory.Delete(login);

                try
                {
                    await run(rig, stop.Token).WaitAsync(AnswerLimit);
                    if (readable && action == "sign-in")
                    {
                        await rig.MappingEndsAsync();
                        Assert.True(rig.Service.IsAuthenticated, "the sign-in ended without signing in to Epic");
                    }
                }
                catch (Exception ex) when (!readable && ex is ServiceUnavailableException or UnauthorizedAccessException)
                {
                    // While the login still refuses the app, a refused read or a refused delete of it is an answer.
                }
                catch (TimeoutException)
                {
                    stuck.Add($"the Epic {action} (login readable again: {readable})");
                }
                await stop.CancelAsync();
            }
        }

        Assert.True(stuck.Count == 0,
            "after one Epic run that could not read the saved login these never answer until the app restarts: "
            + string.Join(", ", stuck));
    }

    /// <summary>
    /// The Xbox refresh says that the saved login could not be read, and still names a download from the stored titles.
    /// Without a login file nobody is signed in.
    /// </summary>
    [Theory]
    [InlineData("refused", OperationStatus.Failed)]
    [InlineData("damaged", OperationStatus.Failed)]
    [InlineData("read error", OperationStatus.Failed)]
    [InlineData("missing", OperationStatus.Completed)]
    public async Task AnXboxRefreshNamesTheUnreadableLoginAndStillNamesDownloadsAsync(string fault, OperationStatus expected)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        await XboxScheduledRefreshProgressTests.SeedUnnamedHaloDownloadAsync(database.Options);
        using var catalog = new StubHttpMessageHandler((_, _) => Task.FromResult(
            StubHttpMessageHandler.JsonResponse(XboxScheduledRefreshProgressTests.HaloBannerCatalog)));
        using var harness = new XboxScheduledRefreshProgressTests.Harness(catalog, database: database.Options,
            createStorage: fault == "read error" ? (paths, encryption) => new FailingXboxStorage(paths, encryption) : null);
        string login = harness.AuthStorage.GetCredentialsFilePath();
        if (fault == "read error") File.WriteAllText(login, "{}");
        Faults.FirstOrDefault(entry => entry.Name == fault).Spoil?.Invoke(login);

        await harness.Service.RefreshNowAsync();
        await harness.Notifications.TerminalRecorded.Task.WaitAsync(TimeSpan.FromSeconds(30));

        XboxScheduledRefreshProgressTests.ProgressSnapshot terminal =
            Assert.Single(harness.Notifications.XboxLifecycleEvents(), e => e.IsTerminal);
        Assert.Equal(expected, terminal.Status);
        Assert.Equal(expected == OperationStatus.Failed, terminal.StageKey == "errors.integration.loginFileUnreadable");
        await using AppDbContext read = new(database.Options);
        Assert.Equal("Halo Infinite", (await read.Downloads.SingleAsync()).GameName);
    }

    // A disk that fails during the read throws a plain IOException, which carries no key.
    private sealed class FailingXboxStorage(IPathResolver paths, SecureStateEncryptionService encryption)
        : XboxAuthStorageService(NullLogger<XboxAuthStorageService>.Instance, paths, encryption)
    {
        protected override XboxAuthData? DecryptPersisted(PersistedXboxAuthData persisted) => throw new IOException("Injected read failure");
    }

    private static Task RefreshAsync(EpicSignInMappingTests.Rig rig, CancellationToken cancellationToken)
        => (Task)DepotImportTests.Invoke(rig.Service, "ExecuteWorkAsync", cancellationToken)!;

    internal static bool IsLoginStore(Type type)
        => type.BaseType is { IsGenericType: true } parent
            && parent.GetGenericTypeDefinition() == typeof(AuthFileStorageServiceBase<,>);

    // The host's start awaits InitializeAsync of every scheduled service and ends when it throws.
    private static async Task<Exception?> StartAsync(Type service, Action<string> spoil)
    {
        if (service == typeof(SteamKit2Service))
        {
            using var steam = new SteamKit2ServiceMappingCancelTests.ServiceHarness(NullLogger<SteamKit2Service>.Instance);
            spoil(SteamStoreOf(steam.State).GetCredentialsFilePath());
            return await Record.ExceptionAsync(() => InitializeAsync(steam.Service));
        }

        using var logins = new IntegrationFixture();
        using var processes = new SignedOutProcesses(new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"unreadable_login_{Guid.NewGuid():N}").Options));
        if (service == typeof(EpicMappingService))
        {
            spoil(logins.Epic.GetCredentialsFilePath());
            return await Record.ExceptionAsync(() => InitializeAsync(processes.EpicOver(logins.Epic)));
        }

        Assert.Equal(typeof(XboxCatalogMappingService), service);
        spoil(logins.Xbox.GetCredentialsFilePath());
        return await Record.ExceptionAsync(() => InitializeAsync(processes.XboxOver(logins.Xbox)));
    }

    private static Task InitializeAsync(ConfigurableScheduledService service)
        => (Task)DepotImportTests.Invoke(service, "InitializeAsync", CancellationToken.None)!;

    private static async Task<Exception?> ReadSettingsAsync(Action<string> spoil)
    {
        using var settings = new SystemConfigVisibilityTests();
        spoil(Path.Combine(settings._root, nameof(IPathResolver.GetSecurityDirectory), "steam_auth", "credentials.json"));
        return await Record.ExceptionAsync(settings.ReadConfigAsync);
    }

    private static async Task<Exception?> ChangeApiKeyAsync(string store, Action<string> spoil)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        (UserSession owner, _) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(installation);
        string oldKey = installation.ApiKey.GetApiKey()!;
        foreach (string path in store switch
        {
            "Steam" => new[] { installation.Logins.Storage.GetCredentialsFilePath(), SteamStoreOf(installation.State).GetCredentialsFilePath() },
            "Epic" => [installation.Logins.Epic.GetCredentialsFilePath()],
            _ => [installation.Logins.Xbox.GetCredentialsFilePath()]
        })
        {
            File.Delete(path);
            spoil(path);
        }

        return await Record.ExceptionAsync(async () =>
        {
            IActionResult answer = await installation.Rotation(owner).RegenerateApiKeyAsync();
            Assert.IsType<ApiKeyRegenerateResponse>(Assert.IsType<OkObjectResult>(answer).Value);
            Assert.NotEqual(oldKey, installation.ApiKey.GetApiKey());
        });
    }

    internal static SteamAuthStorageService SteamStoreOf(StateService state)
        => (SteamAuthStorageService)CacheScanGateHarness.GetField(state, "_steamAuthStorage")!;
}
