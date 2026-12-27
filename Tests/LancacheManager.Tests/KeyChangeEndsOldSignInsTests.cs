using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The owner makes a new API key because somebody else holds the old one, and every session ends with it. A sign-in
/// that showed the old key is over then too, however far it came: nobody is signed in by it once both have finished.
/// </summary>
// A set-up sign-in retires the shared session, which is process-wide (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class KeyChangeEndsOldSignInsTests
{
    internal const string Password = "a password of the owner";
    private const string Subject = "the-owner-at-the-service";

    /// <summary>How far the sign-in is when the owner makes a new key.</summary>
    internal enum Step
    {
        /// <summary>No new key is made, so the sign-in works.</summary>
        NoNewKey,
        /// <summary>The old key was checked and nothing else has happened.</summary>
        KeyChecked,
        /// <summary>The browser is at the sign-in service.</summary>
        AtTheService,
        /// <summary>The new session is about to be stored.</summary>
        SessionStoring,
        /// <summary>The browser holds its cookie.</summary>
        SignedIn
    }

    [Fact]
    public async Task APasswordSignInWithTheOldKeyEndsWithTheKeyAsync()
    {
        var wrong = new List<string>();
        foreach (Step step in new[] { Step.NoNewKey, Step.KeyChecked, Step.SessionStoring, Step.SignedIn })
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = await SeedOwnerAsync(scene);
            var change = new KeyChange(scene, step, await SessionAsync(scene, owner));
            string oldKey = scene.ApiKey.GetApiKey();
            AuthController page = scene.Controller<AuthController>(null, change.Sessions);
            page.Request.Headers.Cookie = await change.HeldCookieAsync(owner);
            ActionResult<LoginResponse> answer = await page.LoginAsync(
                new LoginRequest { Username = owner.Username, Password = Password, ApiKey = oldKey });
            await change.FinishAsync();
            wrong.AddRange(await change.WrongAsync("a password sign-in", page.HttpContext, (answer.Result as ObjectResult)?.StatusCode));
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ASingleSignOnWithTheOldKeyEndsWithTheKeyAsync()
    {
        var wrong = new List<string>();
        foreach (LoginKind kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            foreach (Step step in Enum.GetValues<Step>())
            {
                UserAccount owner = Owner();
                await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
                {
                    access.Mode = AccountMode.ApiKeyOidc;
                    access.SetupVersion = AccessSettings.RequiredSetupVersion;
                    access.Logins.Add(new OidcSettings
                    {
                        Id = AccessService.LoginId(kind),
                        Kind = kind,
                        Authority = Authority(kind) ?? string.Empty,
                        ClientId = "client",
                        ClientSecret = "secret",
                        OwnerIssuer = Authority(kind) ?? GitHubEvents.Issuer,
                        OwnerSubject = Subject,
                        OwnerAccountId = owner.Id
                    });
                });
                await scene.SeedAsync(owner);
                var change = new KeyChange(scene, step, await SessionAsync(scene, owner));
                wrong.AddRange(await SignInOverTheServiceAsync(
                    scene, change, kind, $"a single sign-on over {kind}", new LoginStartRequest(), caller: null));
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The owner sets up a sign-in service, which asks for the key and then for one sign-in at the service.</summary>
    [Fact]
    public async Task ASetupSignInWithTheOldKeyEndsWithTheKeyAsync()
    {
        var wrong = new List<string>();
        foreach (LoginKind kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            foreach (Step step in Enum.GetValues<Step>())
            {
                await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
                UserAccount owner = await SeedOwnerAsync(scene);
                // The owner's browser sends its session cookie when it comes back from the service.
                (string token, UserSession caller) = await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);
                scene.Access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, "client"), owner.Id);
                var change = new KeyChange(scene, step, caller);
                wrong.AddRange(await SignInOverTheServiceAsync(
                    scene,
                    change,
                    kind,
                    $"a set-up sign-in over {kind}",
                    new LoginStartRequest { Setup = true },
                    caller,
                    $"LancacheManager.Session={token}"));
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// With sign-in off, the recovery opened on the host lets the key alone set up a sign-in service, whose first
    /// sign-in becomes the owner.
    /// </summary>
    [Fact]
    public async Task ARecoveryOverAServiceWithTheOldKeyEndsWithTheKeyAsync()
    {
        var wrong = new List<string>();
        foreach (LoginKind kind in new[] { LoginKind.GitHub, LoginKind.CustomOidc })
        {
            // Once it is signed in, sign-in is on and only the new owner can change the key, as in the tests above.
            foreach (Step step in Enum.GetValues<Step>().Where(step => step != Step.SignedIn))
            {
                await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
                {
                    access.Mode = AccountMode.Unauthenticated;
                    access.SetupVersion = AccessSettings.RequiredSetupVersion;
                });
                scene.Access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(kind, "client"), null);
                Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
                var change = new KeyChange(scene, step, caller: null);
                wrong.AddRange(await SignInOverTheServiceAsync(
                    scene,
                    change,
                    kind,
                    $"a recovery over {kind}",
                    new LoginStartRequest { Setup = true, Recovery = true },
                    caller: null));
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>The recovery script proves the key and opens the page that sets a new owner password and signs in.</summary>
    [Fact]
    public async Task ARecoveryOfThePasswordWithTheOldKeyEndsWithTheKeyAsync()
    {
        var wrong = new List<string>();
        foreach (Step step in new[] { Step.NoNewKey, Step.KeyChecked, Step.SessionStoring, Step.SignedIn })
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = await SeedOwnerAsync(scene);
            Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
            var change = new KeyChange(scene, step, await SessionAsync(scene, owner));
            string oldKey = scene.ApiKey.GetApiKey();
            AccountSetupController page = scene.Controller<AccountSetupController>(null);
            page.Request.Headers.Cookie = await change.HeldCookieAsync(owner);
            ActionResult<MessageResponse> answer = await page.RecoverMainAdminPasswordAsync(
                new AccountCredentialsRequest { Username = owner.Username, Password = "a password of the visitor", ApiKey = oldKey },
                change.Sessions,
                scene.App.GetRequiredService<AccountLockout>());
            await change.FinishAsync();
            wrong.AddRange(await change.WrongAsync("a password recovery", page.HttpContext, (answer.Result as ObjectResult)?.StatusCode));
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task ARecoveryOpenedWithTheOldKeyIsClosedByANewKeyAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = await SeedOwnerAsync(scene);
        AccountClaimWindow window = scene.App.GetRequiredService<AccountClaimWindow>();
        Assert.True(window.OpenRecovery());
        Assert.True(window.IsRecoveryOpen);

        await new KeyChange(scene, Step.SignedIn, await SessionAsync(scene, owner)).FinishAsync();

        Assert.False(
            window.IsRecoveryOpen,
            "the recovery of the owner's password, opened with the old key, is still open after a new key was made");
    }

    /// <summary>
    /// The sign-in through the shipped routes: the start with the old key, the way to the service, and the service's
    /// answer, with the new key made at the step <paramref name="change"/> names. A browser that is signed in passes its
    /// session as <paramref name="caller"/> and its session cookie.
    /// </summary>
    private static async Task<List<string>> SignInOverTheServiceAsync(
        SignInModeScene scene,
        KeyChange change,
        LoginKind kind,
        string what,
        LoginStartRequest start,
        UserSession? caller,
        string? cookie = null)
    {
        start.LoginId = AccessService.LoginId(kind);
        start.ApiKey = scene.ApiKey.GetApiKey();
        ActionResult<OidcStartResponse> started = await scene.Controller<AccessController>(caller).StartLoginAsync(start);
        string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
        await change.AtAsync(Step.KeyChecked);

        DefaultHttpContext nobody = new() { RequestServices = scene.App };
        if (scene.Controller<AccessController>(null).GetOidcChallenge(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..])
            is not ChallengeResult challenge)
        {
            await change.FinishAsync();
            return await change.WrongAsync(what, nobody, StatusCodes.Status400BadRequest);
        }
        await change.AtAsync(Step.AtTheService);

        HttpContext answered = await ExternalSignInDatabaseOutageTests.CallbackAsync(
            kind,
            scene.Access,
            ActivatorUtilities.CreateInstance<ExternalSignInService>(scene.App, change.Sessions),
            challenge.Properties!,
            scene.App,
            cookie,
            subject: Subject);
        await change.FinishAsync();
        List<string> wrong = await change.WrongAsync(what, answered, answered.Response.StatusCode);
        // The service was not set up yet when the key changed, so the old key must not finish the setup either.
        if (start.Setup
            && change.Step is Step.KeyChecked or Step.AtTheService
            && scene.Access.GetLoginSettings(start.LoginId, setup: false) is not null)
        {
            wrong.Add($"{what} begun with the old key turned its sign-in service on after the new key was made ({change.Step})");
        }
        return wrong;
    }

    private static string? Authority(LoginKind kind)
        => ExternalSignInDatabaseOutageTests.SetupRequest(kind, "client").Login!.Authority;

    private static UserAccount Owner()
    {
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        owner.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(owner, Password);
        return owner;
    }

    internal static async Task<UserAccount> SeedOwnerAsync(SignInModeScene scene)
    {
        UserAccount owner = Owner();
        await scene.SeedAsync(owner);
        return owner;
    }

    internal static async Task<UserSession> SessionAsync(SignInModeScene scene, UserAccount owner)
        => (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

    /// <summary>
    /// The owner's new key, made once the sign-in reaches <see cref="Step"/>. The sign-in and the key change share one
    /// session service, as in the app, and its database access stops at the step.
    /// </summary>
    internal sealed class KeyChange
    {
        private readonly SignInModeScene _scene;
        private readonly UserSession? _caller;
        private readonly string _oldKey;
        private Task? _made;

        public KeyChange(SignInModeScene scene, Step step, UserSession? caller)
        {
            _scene = scene;
            Step = step;
            _caller = caller;
            _oldKey = scene.ApiKey.GetApiKey();
            var gate = new CleanupCommandGate
            {
                ReaderStarting = (command, _) => SeenAsync(command.CommandText),
                NonQueryStarting = (command, _) => SeenAsync(command.CommandText)
            };
            Sessions = ActivatorUtilities.CreateInstance<SessionService>(
                scene.App,
                new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>(scene.Database.Options).AddInterceptors(gate).Options));
        }

        public Step Step { get; }

        public SessionService Sessions { get; }

        /// <summary>The browser's cookie, whose session is read right after the key was checked.</summary>
        public async Task<string> HeldCookieAsync(UserAccount owner)
            => $"LancacheManager.Session={(await _scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken}";

        private Task SeenAsync(string command)
            => command.Contains("INSERT INTO \"UserSessions\"", StringComparison.Ordinal) ? AtAsync(Step.SessionStoring)
                : command.Contains("FROM \"UserSessions\"", StringComparison.Ordinal) ? AtAsync(Step.KeyChecked)
                : Task.CompletedTask;

        /// <summary>
        /// Makes the new key when the sign-in is at its step, and holds the sign-in there until it is made. A repair may
        /// make the key change wait for the sign-in instead, so the hold ends after a few seconds.
        /// </summary>
        public async Task AtAsync(Step step)
        {
            if (step != Step || _made is not null)
                return;
            var made = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            _made = made.Task.Unwrap();
            made.SetResult(Task.Run(MakeAsync));
            await Task.WhenAny(_made, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        /// <summary>The sign-in is answered; the new key is made now when that was its step, and its work ends.</summary>
        public async Task FinishAsync()
        {
            await AtAsync(Step.SignedIn);
            if (Step == Step.NoNewKey)
                return;
            Assert.True(_made is not null, $"the sign-in never reached the step {Step}");
            await _made;
            Assert.NotEqual(_oldKey, _scene.ApiKey.GetApiKey());
        }

        private async Task MakeAsync()
        {
            ApiKeysController page = _scene.Controller<ApiKeysController>(
                _caller,
                Sessions,
                _scene.Processes.Steam,
                _scene.Processes.Epic,
                _scene.Processes.Xbox,
                new AuthenticationHelper(_scene.ApiKey, NullLogger<AuthenticationHelper>.Instance));
            // The proof this route asks for while sign-in is off.
            page.Request.Headers["X-Api-Key"] = _oldKey;
            Assert.IsType<OkObjectResult>(await page.RegenerateApiKeyAsync());
        }

        /// <summary>What is wrong once the sign-in and the new key have both finished.</summary>
        public async Task<List<string>> WrongAsync(string what, HttpContext browser, int? answer)
        {
            string? cookie = browser.Response.Headers.SetCookie
                .Select(set => set!.Split(';')[0])
                .LastOrDefault(set => set.StartsWith("LancacheManager.Session=", StringComparison.Ordinal));
            var next = new DefaultHttpContext();
            next.Request.Headers.Cookie = cookie;
            bool signedIn = SessionService.TokenFromCookie(next) is { Length: > 0 } token
                && await _scene.Sessions.ValidateSessionAsync(token) is not null;
            if (Step == Step.NoNewKey)
                return signedIn ? [] : [$"{what} does not work without a new key either (answered {answer})"];

            var wrong = new List<string>();
            if (signedIn)
                wrong.Add($"{what} with the old key is signed in after the new key was made ({Step})");
            (_, int live) = await _scene.LeftoverAccountsAsync();
            if (live != 0 && !signedIn)
                wrong.Add($"{what} with the old key leaves {live} open sessions after the new key was made ({Step})");
            return wrong;
        }
    }
}
