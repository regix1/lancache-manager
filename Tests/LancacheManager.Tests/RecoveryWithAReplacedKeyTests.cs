using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// The owner makes a new API key because somebody else holds the old one. A request sent with the old key may be on its
/// way at that moment: one that sets the owner's password, chooses who signs in, or names another database. Such a
/// request is refused once the key is replaced, and it leaves everything as it was, however far it came.
/// </summary>
// Ending sessions touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class RecoveryWithAReplacedKeyTests
{
    internal const string NewPassword = "a password of the visitor";

    /// <summary>Asks for the owner's password alone, so whoever sets it is the owner from then on.</summary>
    [Fact]
    public async Task ARecoveryLeavesTheOwnersPasswordAsync()
    {
        var wrong = new List<string>();
        await ReplaceAtEveryStopAsync(atLeast: 5, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene);
            UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);
            string browserToken = (await scene.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).RawToken;
            Assert.True(scene.App.GetRequiredService<AccountClaimWindow>().OpenRecovery());
            AccountSetupController? page = null;

            HeldRequest held = await HoldAsync(scene, session, stop, "INSERT INTO \"UserSessions\"", async (contexts, hasher, oldKey) =>
            {
                page = scene.Controller<AccountSetupController>(null, contexts, hasher);
                page.Request.Headers.Cookie = $"LancacheManager.Session={browserToken}";
                return (await page.RecoverMainAdminPasswordAsync(
                    new AccountCredentialsRequest { Username = owner.Username, Password = NewPassword, ApiKey = oldKey },
                    ActivatorUtilities.CreateInstance<SessionService>(scene.App, contexts),
                    scene.App.GetRequiredService<AccountLockout>())).Result;
            });

            UserAccount stored = await OwnerAsync(scene);
            if (held.KeyReplacedAt is null)
            {
                string cookie = SetupSignInMeetsTheFirstAdministratorTests.SessionCookieOf(
                    Assert.IsType<AccountSetupController>(page).HttpContext);
                if (held.Status != StatusCodes.Status200OK
                    || !Opens(stored, NewPassword)
                    || Opens(stored, KeyChangeEndsOldSignInsTests.Password)
                    || !(await scene.AuthenticateAsync(cookie)).Result.Succeeded)
                {
                    wrong.Add($"with the present key the recovery does not set the password and sign in (answered {held.Status})");
                }
            }
            else
            {
                AddIfNotRefused(wrong, held);
                if (Opens(stored, NewPassword) || !Opens(stored, KeyChangeEndsOldSignInsTests.Password))
                    wrong.Add($"key replaced {held.KeyReplacedAt}: the owner's password is the one sent with the old key");
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>An owner who only used single sign-on so far sets a first password, which also needs the key.</summary>
    [Fact]
    public async Task AFirstPasswordOfTheOwnerIsNotStoredAsync()
    {
        var wrong = new List<string>();
        await ReplaceAtEveryStopAsync(atLeast: 4, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
            UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
            owner.PasswordHash = string.Empty;
            await scene.SeedAsync(owner);
            UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, owner);

            HeldRequest held = await HoldAsync(scene, session, stop, "UPDATE \"UserAccounts\"", async (contexts, hasher, oldKey) =>
                (await scene.Controller<AccountSetupController>(session, contexts, hasher).SetMainAdminPasswordAsync(
                    new AccountCredentialsRequest { Username = "visitor", Password = NewPassword, ApiKey = oldKey },
                    scene.App.GetRequiredService<AccountLockout>())).Result);

            UserAccount stored = await OwnerAsync(scene);
            if (held.KeyReplacedAt is null)
            {
                if (held.Status != StatusCodes.Status200OK || !Opens(stored, NewPassword) || stored.Username != "visitor")
                    wrong.Add($"with the present key the first password is not set (answered {held.Status})");
            }
            else
            {
                AddIfNotRefused(wrong, held);
                if (!string.IsNullOrEmpty(stored.PasswordHash) || stored.Username != "owner")
                    wrong.Add($"key replaced {held.KeyReplacedAt}: the owner has the name and password sent with the old key");
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>With sign-in off the key alone chooses how people sign in: with passwords, or through a service.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignInSetupStoresNothingAsync(bool withService)
    {
        var wrong = new List<string>();
        await ReplaceAtEveryStopAsync(atLeast: 1, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
            {
                access.Mode = AccountMode.Unauthenticated;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
            });
            bool Stored() => scene.State.GetState().Access is not
                { Mode: AccountMode.Unauthenticated, PendingMode: null, PendingOidc: null, Oidc: null, Logins.Count: 0 };

            HeldRequest held = await HoldAsync(scene, caller: null, stop, lastCommand: null, async (contexts, _, oldKey) =>
            {
                AccessSetupRequest request = withService
                    ? ExternalSignInDatabaseOutageTests.SetupRequest(LoginKind.CustomOidc, "client")
                    : new AccessSetupRequest { Mode = AccountMode.ApiKeyPassword };
                request.ApiKey = oldKey;
                var access = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), contexts);
                return (await scene.Controller<AccessController>(null, access).SetUpAsync(request)).Result;
            }, Stored);

            if (held.KeyReplacedAt is null)
            {
                if (held.Status != StatusCodes.Status200OK || !Stored())
                    wrong.Add($"with the present key the setup stores nothing (answered {held.Status})");
            }
            else
            {
                AddIfNotRefused(wrong, held);
                if (Stored())
                    wrong.Add($"key replaced {held.KeyReplacedAt}: the {(withService ? "sign-in service" : "mode")} sent with the old key is stored");
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// With sign-in off and accounts left from before, the key alone also confirms their deletion. The request is held
    /// before it counts the accounts, which is its last command before the delete begins.
    /// </summary>
    [Fact]
    public async Task ASwitchToNoSignInDeletesNoAccountAsync()
    {
        var wrong = new List<string>();
        await ReplaceAtEveryStopAsync(atLeast: 1, async stop =>
        {
            await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
            {
                access.Mode = AccountMode.Unauthenticated;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
            });
            await scene.SeedAsync(
                SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true),
                SignInModeScene.Account(Guid.NewGuid(), "person", SessionType.User, mainAdmin: false));

            HeldRequest held = await HoldAsync(scene, caller: null, stop, "FROM \"UserAccounts\"", async (contexts, _, oldKey) =>
            {
                AccessSetupRequest request = scene.UnauthenticatedSwitchRequest(accountCount: 2);
                request.ApiKey = oldKey;
                var access = new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), contexts);
                return (await scene.Controller<AccessController>(null, access).SetUpAsync(request)).Result;
            });

            int left = (await scene.LeftoverAccountsAsync()).Usernames.Count;
            if (held.KeyReplacedAt is null)
            {
                if (held.Status != StatusCodes.Status200OK || left != 0)
                    wrong.Add($"with the present key {left} accounts are left (answered {held.Status})");
            }
            else
            {
                AddIfNotRefused(wrong, held);
                if (left != 2)
                    wrong.Add($"key replaced {held.KeyReplacedAt}: {2 - left} of 2 accounts are deleted");
            }
            return held.KeyReplacedAt is not null;
        });
        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>
    /// The form for an external database decides which database the app opens at its next start. It first signs in to
    /// that database, which is held here until the key is replaced. The form also has to work while the app's own
    /// database is down, as it is here throughout.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADatabaseFormWritesNothingAsync(bool keyReplaced)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserSession session = await KeyChangeEndsOldSignInsTests.SessionAsync(scene, await KeyChangeEndsOldSignInsTests.SeedOwnerAsync(scene));
        IPathResolver paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
        ((PathResolverProxy)(object)paths).Root = scene.Root;
        var noDatabase = new ThrowingDbContextFactory();
        SetupController form = scene.Controller<SetupController>(
            null,
            paths,
            noDatabase,
            new AuthenticationHelper(scene.ApiKey, NullLogger<AuthenticationHelper>.Instance),
            DispatchProxy.Create<IAntiforgery, NullReturningProxy>(),
            new AccessService(scene.State, scene.App.GetRequiredService<IConfiguration>(), noDatabase));
        form.Request.Headers["X-Api-Key"] = scene.ApiKey.GetApiKey();
        var change = new KeyChangeEndsOldSignInsTests.KeyChange(scene, KeyChangeEndsOldSignInsTests.Step.SignedIn, session);

        (int? status, bool written) = await SaveDatabaseFormAsync(
            scene,
            paths,
            form,
            () => keyReplaced ? change.AtAsync(KeyChangeEndsOldSignInsTests.Step.SignedIn) : Task.CompletedTask);

        if (keyReplaced)
            await change.FinishAsync();
        Assert.True(keyReplaced ? status >= StatusCodes.Status400BadRequest && !written : status == StatusCodes.Status200OK && written,
            $"{(keyReplaced ? "key replaced during the connection test" : "present key")}: the form is answered {status}, "
            + $"and the file with the database settings is {(written ? "written" : "not written")}");
    }

    /// <summary>
    /// Sends the form for an external database and runs <paramref name="meanwhileAsync"/> while the form waits for that
    /// database to answer. Returns the status it is answered with and whether the file with the settings was written.
    /// </summary>
    internal static async Task<(int? Status, bool Written)> SaveDatabaseFormAsync(
        SignInModeScene scene, IPathResolver paths, SetupController form, Func<Task> meanwhileAsync)
    {
        var server = new NpgsqlConnectionStringBuilder(scene.Database.ConnectionString);
        string role = "lm_form_" + Guid.NewGuid().ToString("N")[..12];
        string password = Guid.NewGuid().ToString("N");
        await TestDatabase.ExecuteAsync(scene.Database.ConnectionString, $"CREATE ROLE {role} SUPERUSER LOGIN PASSWORD '{password}'");
        string? previousMode = Environment.GetEnvironmentVariable("POSTGRES_MODE");
        Environment.SetEnvironmentVariable("POSTGRES_MODE", "external");
        // The database of the form listens on a port of its own. It takes the connection and says nothing until the
        // relay to the database of this test run starts.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        Task relay = Task.CompletedTask;
        try
        {
            Task<ActionResult<SetExternalDbCredentialsResponse>> saving = Task.Run(() => form.SetExternalCredentialsAsync(
                new SetExternalDbCredentialsRequest
                {
                    Host = "127.0.0.1",
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    Database = server.Database!,
                    Username = role,
                    Password = password
                }));
            Assert.True(listener.Server.Poll(TimeSpan.FromSeconds(30), SelectMode.SelectRead), "the form never tried the database");
            await meanwhileAsync();
            relay = SavedDatabaseFormStartTests.RelayAsync(listener, server.Host!, server.Port, stop.Token);
            int? status = ((await saving).Result as IStatusCodeActionResult)?.StatusCode;
            return (status, File.Exists(paths.GetPostgresCredentialsPath()));
        }
        finally
        {
            Environment.SetEnvironmentVariable("POSTGRES_MODE", previousMode);
            await stop.CancelAsync();
            await relay;
            NpgsqlConnection.ClearAllPools();
            await TestDatabase.ExecuteAsync(scene.Database.ConnectionString, $"DROP ROLE IF EXISTS {role}");
        }
    }

    /// <summary>
    /// Runs the request once for each stop, with the key replaced there, and once more to its end with the present key.
    /// <paramref name="replaceAtAsync"/> gives false for that last run.
    /// </summary>
    internal static async Task ReplaceAtEveryStopAsync(int atLeast, Func<int, Task<bool>> replaceAtAsync)
    {
        int stops = 0;
        while (await replaceAtAsync(stops + 1))
            Assert.True(++stops < 50, "the request never came to its end");
        Assert.True(stops >= atLeast, $"the request was held only {stops} times");
    }

    /// <summary>
    /// Holds the request at its stop number <paramref name="stop"/>, replaces the key there and lets the request go on.
    /// It stops before each command up to <paramref name="lastCommand"/>, or until <paramref name="done"/>, while a
    /// password is hashed and right after an account is stored. When it ends before that stop the key stays.
    /// <paramref name="fault"/> sees each of the request's commands after the stop before it.
    /// </summary>
    internal static async Task<HeldRequest> HoldAsync(
        SignInModeScene scene,
        UserSession? caller,
        int stop,
        string? lastCommand,
        Func<TestDbContextFactory, IPasswordHasher<UserAccount>, string, Task<IActionResult?>> requestAsync,
        Func<bool>? done = null,
        CleanupCommandGate? fault = null)
    {
        string oldKey = scene.ApiKey.GetApiKey();
        string place = string.Empty;
        bool ended = false;
        IActionResult? answer = null;
        var request = new SignInWhileItsAccountIsDeletedTests.SteppedRequest(async steps =>
        {
            Task StopAsync(string here)
            {
                place = here;
                return steps.StopAsync();
            }

            bool lastSeen = false;
            Task BeforeAsync(DbCommand command)
            {
                if (lastSeen || done?.Invoke() == true)
                    return Task.CompletedTask;
                lastSeen = lastCommand is not null && command.CommandText.Contains(lastCommand, StringComparison.Ordinal);
                IEnumerable<string> words = command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(3);
                return StopAsync($"before {string.Join(' ', words)}");
            }

            TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, new CleanupCommandGate
            {
                ReaderStarting = (command, _) => BeforeAsync(command),
                NonQueryStarting = (command, _) => BeforeAsync(command),
                ReaderFinished = (command, _) => command.CommandText.Contains("UPDATE \"UserAccounts\"", StringComparison.Ordinal)
                    ? StopAsync("after the new password is stored")
                    : Task.CompletedTask
            }, fault ?? new CleanupCommandGate());
            var hasher = new AccountWriteDuringSignInOffSwitchTests.SwitchWhileHashing(async () =>
            {
                await StopAsync("while the new password is hashed");
                return null;
            });
            // The key change also deletes the sessions a request may be working on. What it throws then is an error answer.
            if (await Record.ExceptionAsync(async () => answer = await requestAsync(contexts, hasher, oldKey)) is not null)
                answer = new StatusCodeResult(StatusCodes.Status500InternalServerError);
            ended = true;
        });

        for (int step = 0; step < stop && !ended; step++)
            await request.StepAsync(besideAnother: false);
        string? replacedAt = ended ? null : place;
        if (replacedAt is not null)
        {
            var change = new KeyChangeEndsOldSignInsTests.KeyChange(scene, KeyChangeEndsOldSignInsTests.Step.SignedIn, caller);
            await change.AtAsync(KeyChangeEndsOldSignInsTests.Step.SignedIn);
            await request.FinishAsync();
            await change.FinishAsync();
        }
        else
        {
            await request.FinishAsync();
        }
        return new HeldRequest(replacedAt, (answer as IStatusCodeActionResult)?.StatusCode);
    }

    internal static void AddIfNotRefused(List<string> wrong, HeldRequest held)
    {
        if (held.Status is not >= StatusCodes.Status400BadRequest)
            wrong.Add($"key replaced {held.KeyReplacedAt}: the request is answered {held.Status}");
    }

    internal static async Task<UserAccount> OwnerAsync(SignInModeScene scene)
    {
        await using AppDbContext context = await scene.Database.Factory.CreateDbContextAsync();
        return await context.UserAccounts.SingleAsync(account => account.IsMainAdmin);
    }

    internal static bool Opens(UserAccount account, string password)
        => !string.IsNullOrEmpty(account.PasswordHash)
            && new PasswordHasher<UserAccount>().VerifyHashedPassword(account, account.PasswordHash, password)
                != PasswordVerificationResult.Failed;

    /// <summary>Where the key was replaced, or null when it was not, and the status the request was answered with.</summary>
    internal sealed record HeldRequest(string? KeyReplacedAt, int? Status);
}
