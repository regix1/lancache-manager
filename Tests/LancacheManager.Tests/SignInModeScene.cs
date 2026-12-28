using System.Reflection;
using System.Text.Encodings.Web;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.EpicMapping;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Core.Services.Xbox;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LancacheManager.Tests;

/// <summary>
/// One installation for the sign-in mode tests: its database, its state file, its API key, the session
/// and access services, and the Steam, Epic and Xbox login stores. Every controller is built from the one
/// service list the app would resolve it from, so a controller that takes a new dependency still binds.
/// A restart keeps the database, the state file and the login files and builds new services over them.
/// </summary>
internal sealed class SignInModeScene : IAsyncDisposable
{
    private readonly bool _ownsInstallation;
    private SignedOutProcesses? _processes;

    private SignInModeScene(
        string root,
        TestDatabase database,
        IntegrationFixture logins,
        IReadOnlyDictionary<string, string?> settings,
        bool ownsInstallation,
        Func<string, StateService>? createState = null)
    {
        Root = root;
        Database = database;
        Logins = logins;
        _ownsInstallation = ownsInstallation;
        ResetSharedSession();

        var values = new Dictionary<string, string?>(settings, StringComparer.Ordinal)
        {
            ["Security:ApiKeyPath"] = Path.Combine(root, "api-key.txt")
        };
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        string stateRoot = Path.Combine(root, "state");
        State = createState?.Invoke(stateRoot) ?? StateTestMethods.CreateStateService(stateRoot);
        ApiKey = new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, pathResolver: null!);
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var connections = new ConnectionTrackingService(NullLogger<ConnectionTrackingService>.Instance);
        Sessions = new SessionService(
            database.Factory,
            ApiKey,
            NullLogger<SessionService>.Instance,
            State,
            notifications,
            configuration,
            connectionTrackingService: connections);
        Access = new AccessService(State, configuration, database.Factory);
        App = new ServiceCollection()
            .AddOptions()
            .AddLogging()
            .AddSingleton(configuration)
            .AddSingleton(State)
            .AddSingleton(ApiKey)
            .AddSingleton(Sessions)
            .AddSingleton(Access)
            .AddSingleton(new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance))
            .AddSingleton(connections)
            .AddSingleton(notifications)
            .AddSingleton(new OidcChallengeStore(TimeProvider.System))
            .AddSingleton<IPasswordHasher<UserAccount>>(new PasswordHasher<UserAccount>())
            .AddSingleton(new IdentityAuditService(database.Factory, NullLogger<IdentityAuditService>.Instance))
            .AddSingleton(new AccountLockout(NullLogger<AccountLockout>.Instance))
            .AddSingleton<SteamAuthStorageService>(logins.Storage)
            .AddSingleton(logins.Epic)
            .AddSingleton(logins.Xbox)
            .AddSingleton<IDbContextFactory<AppDbContext>>(database.Factory)
            .BuildServiceProvider();
    }

    public string Root { get; }
    public TestDatabase Database { get; }
    public IntegrationFixture Logins { get; }
    public StateService State { get; }
    public ApiKeyService ApiKey { get; }
    public SessionService Sessions { get; }
    public AccessService Access { get; }
    public ServiceProvider App { get; }

    /// <summary>Processes with nothing signed in, built on first use, for a rotation whose test is not about them.</summary>
    internal SignedOutProcesses Processes => _processes ??= new SignedOutProcesses(Database.Factory);

    /// <summary>
    /// A new installation whose process reads <paramref name="settings"/> as its configuration and whose
    /// state file starts with the access settings <paramref name="access"/> writes.
    /// </summary>
    public static async Task<SignInModeScene> CreateAsync(
        IReadOnlyDictionary<string, string?> settings,
        Action<AccessSettings> access,
        Func<string, StateService>? createState = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"lcm-sign-in-mode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var scene = new SignInModeScene(root, await TestDatabase.CreateAsync(), new IntegrationFixture(), settings, ownsInstallation: true, createState);
        scene.State.UpdateAccess(access);
        return scene;
    }

    /// <summary>An installation with sign-in on and a finished setup.</summary>
    internal static Task<SignInModeScene> SignedInInstallationAsync()
        => SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.ApiKeyPassword;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });

    /// <summary>
    /// An installation in <paramref name="mode"/> with a finished setup and a GitHub login, which
    /// <paramref name="login"/> can change.
    /// </summary>
    internal static Task<SignInModeScene> GitHubInstallationAsync(
        AccountMode mode,
        Action<OidcSettings>? login = null,
        Func<string, StateService>? createState = null)
        => CreateAsync(
            new Dictionary<string, string?>(),
            access =>
            {
                var github = new OidcSettings
                {
                    Id = "github",
                    Kind = LoginKind.GitHub,
                    ClientId = "github-client",
                    ClientSecret = "secret",
                    DisplayName = "GitHub"
                };
                login?.Invoke(github);
                access.Mode = mode;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
                access.Logins.Add(github);
            },
            createState);

    /// <summary>
    /// The same installation after the container restarts with <paramref name="settings"/>: the process
    /// memory is new, the database, the state file and the login files are kept.
    /// </summary>
    public SignInModeScene Restart(IReadOnlyDictionary<string, string?> settings)
        => new(Root, Database, Logins, settings, ownsInstallation: false);

    /// <summary>Whether the next start clears every session, which it does after printing the full key.</summary>
    internal async Task<bool> NextStartClearsSessionsAsync()
    {
        await using var restarted = Restart(new Dictionary<string, string?>());
        restarted.ApiKey.GetApiKey();
        return restarted.ApiKey.WasNewKeyGenerated;
    }

    public static UserAccount Account(Guid id, string username, SessionType role, bool mainAdmin) => new()
    {
        Id = id,
        Username = username,
        Role = role,
        IsMainAdmin = mainAdmin,
        CreatedAtUtc = DateTime.UtcNow,
        PasswordHash = "seeded"
    };

    public async Task SeedAsync(params UserAccount[] accounts)
    {
        await using var seed = await Database.Factory.CreateDbContextAsync();
        seed.UserAccounts.AddRange(accounts);
        await seed.SaveChangesAsync();
    }

    /// <summary>
    /// The owner's confirmed switch to unauthenticated mode, confirming <paramref name="accountCount"/> accounts.
    /// </summary>
    public AccessSetupRequest UnauthenticatedSwitchRequest(int accountCount)
        => UnauthenticatedModeWipesAccountsTests.ConfirmingAccountWipe(new AccessSetupRequest
        {
            Mode = AccountMode.Unauthenticated,
            AcknowledgeUnauthenticated = true,
            ApiKey = ApiKey.GetApiKey()
        }, accountCount);

    /// <summary>The usernames of the accounts that exist and the count of account sessions still live.</summary>
    public async Task<(List<string> Usernames, int LiveSessions)> LeftoverAccountsAsync()
    {
        await using var read = await Database.Factory.CreateDbContextAsync();
        var usernames = await read.UserAccounts.Select(account => account.Username).ToListAsync();
        var liveSessions = await read.UserSessions.CountAsync(session => session.AccountId != null && !session.IsRevoked);
        return (usernames, liveSessions);
    }

    /// <summary>Whether the account with <paramref name="accountId"/> exists.</summary>
    internal async Task<bool> AccountExistsAsync(Guid accountId)
    {
        await using AppDbContext read = await Database.Factory.CreateDbContextAsync();
        return await read.UserAccounts.AnyAsync(account => account.Id == accountId);
    }

    /// <summary>The start-up step every start runs before the first request.</summary>
    public Task StartAsync()
        => new FirstAdminSessionResetService(
                Database.Factory,
                App.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<FirstAdminSessionResetService>.Instance)
            .StartAsync(CancellationToken.None);

    /// <summary>A controller answering a request made on <paramref name="caller"/>.</summary>
    public T Controller<T>(UserSession? caller, params object[] parts) where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(App, parts);
        var request = new DefaultHttpContext { RequestServices = App };
        if (caller is not null)
            request.Items["Session"] = caller;
        controller.ControllerContext = new ControllerContext { HttpContext = request };
        return controller;
    }

    /// <summary>
    /// The key rotation asked for on <paramref name="caller"/>. A process service left null is one with nothing signed
    /// in, whose sign-out succeeds.
    /// </summary>
    internal ApiKeysController Rotation(
        UserSession caller,
        EpicMappingService? epicMapping = null,
        XboxCatalogMappingService? xboxMapping = null,
        IDbContextFactory<AppDbContext>? contexts = null)
    {
        var request = new DefaultHttpContext { RequestServices = App };
        request.Items["Session"] = caller;
        return new ApiKeysController(
            contexts ?? Database.Factory,
            ApiKey,
            steamKit2Service: Processes.Steam,
            xboxCatalogMappingService: xboxMapping ?? Processes.Xbox,
            epicMappingService: epicMapping ?? Processes.Epic,
            Logins.Storage,
            Logins.Xbox,
            Logins.Epic,
            State,
            Sessions,
            App.GetRequiredService<IdentityAuditService>(),
            App.GetRequiredService<IConfiguration>(),
            new AuthenticationHelper(ApiKey, NullLogger<AuthenticationHelper>.Instance),
            NullLogger<ApiKeysController>.Instance,
            Access)
        {
            ControllerContext = new ControllerContext { HttpContext = request }
        };
    }

    /// <summary>The shipped cookie check on a request that carries <paramref name="cookie"/>.</summary>
    public async Task<(AuthenticateResult Result, HttpContext Request)> AuthenticateAsync(string cookie)
    {
        var request = new DefaultHttpContext { RequestServices = App };
        request.Request.Headers.Cookie = cookie;
        var handler = new SessionAuthenticationHandler(
            App.GetRequiredService<IOptionsMonitor<AuthenticationSchemeOptions>>(),
            NullLoggerFactory.Instance,
            UrlEncoder.Default);
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionAuthenticationHandler.SchemeName, null, typeof(SessionAuthenticationHandler)),
            request);
        return (await handler.AuthenticateAsync(), request);
    }

    /// <summary>Another request deletes the account.</summary>
    internal async Task DeleteElsewhereAsync(Guid accountId)
    {
        await using AppDbContext other = await Database.Factory.CreateDbContextAsync();
        await other.UserAccounts.Where(account => account.Id == accountId).ExecuteDeleteAsync();
    }

    /// <summary>
    /// A database context source on the scene's database that runs <paramref name="loaded"/> after each
    /// account query is sent, with the query's 1-based number, before its rows are read; <c>Loads</c> reads
    /// how many queries ran.
    /// </summary>
    internal (IDbContextFactory<AppDbContext> Contexts, Func<int> Loads) WatchAccountLoads(Func<int, Task> loaded)
    {
        int count = 0;
        var gate = new CleanupCommandGate
        {
            ReaderFinished = async (command, _) =>
            {
                if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)
                    && command.CommandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    await loaded(++count);
                }
            }
        };
        DbContextOptions<AppDbContext> intercepted = new DbContextOptionsBuilder<AppDbContext>(Database.Options)
            .AddInterceptors(gate)
            .Options;
        return (new TestDbContextFactory(intercepted), () => count);
    }

    /// <summary>The shared session is process memory, so a new process starts without it.</summary>
    public static void ResetSharedSession()
    {
        foreach (var (name, value) in new (string, object?)[] { ("_authDisabledAdminSession", null), ("_authDisabledRetryAfterUtc", DateTime.MinValue) })
        {
            (typeof(SessionService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException($"SessionService no longer has a static {name}."))
                .SetValue(null, value);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        _processes?.Dispose();
        if (!_ownsInstallation)
            return;
        ResetSharedSession();
        await Database.DisposeAsync();
        Logins.Dispose();
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}

/// <summary>
/// The Steam, Epic and Xbox processes of an installation with nothing signed in, over login stores of their own, for a
/// key rotation whose test is not about them: their sign-out succeeds and touches none of the stores the test reads.
/// </summary>
internal sealed class SignedOutProcesses : IDisposable
{
    private readonly IntegrationFixture _logins = new();
    // Its scopes resolve no prefill daemon, so the Steam sign-out ends no prefill session.
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IHostApplicationLifetime>(new OperationRepairTests.HostLifetime())
        .BuildServiceProvider();
    private readonly HttpClient _http;
    private readonly ISignalRNotificationService _notifications;
    private readonly IDbContextFactory<AppDbContext> _database;
    private readonly List<IDisposable> _built = [];

    /// <param name="servers">Answers the requests to Epic and Xbox. Left null a request reaches the real servers.</param>
    /// <param name="notifications">Receives what the Epic and Xbox processes announce. Left null nothing is recorded.</param>
    public SignedOutProcesses(
        IDbContextFactory<AppDbContext> database,
        HttpMessageHandler? servers = null,
        ISignalRNotificationService? notifications = null)
    {
        _database = database;
        _http = servers is null ? new HttpClient() : new HttpClient(servers);
        _notifications = notifications ?? DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>();
        Steam = SteamOver(_logins);
        Epic = EpicOver(_logins.Epic);
        Xbox = XboxOver(_logins.Xbox);
    }

    public SteamKit2Service Steam { get; }
    public EpicMappingService Epic { get; }
    public XboxCatalogMappingService Xbox { get; }

    /// <summary>
    /// A Steam process signed out through the store of <paramref name="logins"/>, which holds no Steam Web API key.
    /// </summary>
    // Only the sign-out runs, and without a key it reaches none of the services left null here.
    public SteamKit2Service SteamOver(IntegrationFixture logins) => Keep(new SteamKit2Service(
        NullLogger<SteamKit2Service>.Instance,
        _services.GetRequiredService<IServiceScopeFactory>(),
        steamService: null!,
        picsDataService: null!,
        logins.State,
        httpClientFactory: null!,
        DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
        steamWebApiService: null!,
        logins.Storage,
        DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
        prefillCache: null!));

    /// <summary>An Epic process signed in and out through <paramref name="storage"/>.</summary>
    public EpicMappingService EpicOver(EpicAuthStorageService storage) => Keep(new EpicMappingService(
        NullLogger<EpicMappingService>.Instance,
        new EpicApiDirectClient(_http, NullLogger<EpicApiDirectClient>.Instance),
        storage,
        _notifications,
        _database,
        DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
        _services.GetRequiredService<IServiceScopeFactory>(),
        DispatchProxy.Create<IStateService, NullReturningProxy>()));

    /// <summary>An Xbox process signed in and out through <paramref name="storage"/>.</summary>
    public XboxCatalogMappingService XboxOver(XboxAuthStorageService storage) => Keep(new XboxCatalogMappingService(
        NullLogger<XboxCatalogMappingService>.Instance,
        _services.GetRequiredService<IServiceScopeFactory>(),
        new XboxMappingService(
            _database,
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new XboxApiDirectClient(_http, NullLogger<XboxApiDirectClient>.Instance),
            NullLogger<XboxMappingService>.Instance),
        new XboxAuthClient(_http, NullLogger<XboxAuthClient>.Instance),
        storage,
        _notifications,
        DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
        DispatchProxy.Create<IStateService, NullReturningProxy>()));

    private T Keep<T>(T process) where T : IDisposable
    {
        _built.Add(process);
        return process;
    }

    public void Dispose()
    {
        foreach (var process in _built)
            process.Dispose();
        _http.Dispose();
        _services.Dispose();
        _logins.Dispose();
    }
}
