using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Two first sign-ins of one allowed person arrive with an API key that is replaced while both are in flight.
/// Both must fail without leaving the account row they created, including when both try to remove it at once.
/// </summary>
// Rotating the API key and ending sessions touch the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class TwoFirstSignInsKeyChangeTests
{
    private const string Subject = "new-person";
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task TwoFirstSignInsDuringAKeyChangeLeaveNoAccountAndAnswerExpiredAsync(LoginKind kind)
    {
        await using SignInModeScene scene = await InstallationAsync(kind);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        string oldKey = scene.ApiKey.GetApiKey();
        Microsoft.AspNetCore.Authentication.AuthenticationProperties firstProperties = await StartAsync(scene, kind, oldKey);
        Microsoft.AspNetCore.Authentication.AuthenticationProperties secondProperties = await StartAsync(scene, kind, oldKey);

        var firstLookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keyChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstInsertedAccount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSessionSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int firstLoads = 0;
        int secondLoads = 0;
        int firstSaved = 0;
        int secondSaved = 0;
        ExternalSignInService firstSignIns = SignIns(
            scene,
            new AccountInsertGate(onSaved: () => firstInsertedAccount.TrySetResult()),
            new CleanupCommandGate
            {
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsAccountSelect(command.CommandText) && Interlocked.Increment(ref firstLoads) == 1)
                    {
                        firstLookedUp.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await keyChanged.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });
        ExternalSignInService secondSignIns = SignIns(
            scene,
            new AccountInsertGate(onSaving: () => firstInsertedAccount.Task.WaitAsync(_waitLimit)),
            new CleanupCommandGate
            {
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsAccountSelect(command.CommandText) && Interlocked.Increment(ref secondLoads) == 1)
                    {
                        secondLookedUp.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await keyChanged.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstFinished.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstFinished.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });

        Task<HttpContext> firstRun = RunCallbackAsync(kind, scene, firstSignIns, firstProperties, () =>
        {
            firstLookedUp.TrySetResult();
            firstInsertedAccount.TrySetResult();
            firstFinished.TrySetResult();
        });
        Task<HttpContext> secondRun = RunCallbackAsync(kind, scene, secondSignIns, secondProperties, () =>
        {
            secondLookedUp.TrySetResult();
            secondSessionSaved.TrySetResult();
        });

        await Task.WhenAll(firstLookedUp.Task, secondLookedUp.Task).WaitAsync(_waitLimit);
        Assert.IsType<OkObjectResult>(await scene.Rotation(owner).RegenerateApiKeyAsync());
        Assert.NotEqual(oldKey, scene.ApiKey.GetApiKey());
        keyChanged.TrySetResult();

        HttpContext firstCallback = await firstRun.WaitAsync(_waitLimit);
        firstFinished.TrySetResult();
        HttpContext secondCallback = await secondRun.WaitAsync(_waitLimit);

        string expired = OidcEvents.FailureLocation("expired", returnToSetup: false);
        string unavailable = OidcEvents.FailureLocation("unavailable", returnToSetup: false);
        Assert.True(firstSaved == 1 && secondSaved == 1, $"expected both session inserts (first={firstSaved}, second={secondSaved})");
        Assert.Equal(expired, firstCallback.Response.Headers.Location.ToString());
        Assert.Equal(unavailable, secondCallback.Response.Headers.Location.ToString());
        (List<string> accounts, int liveSessions) = await scene.LeftoverAccountsAsync();
        Assert.Equal(["owner"], accounts);
        Assert.Equal(0, liveSessions);
    }

    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task TwoConcurrentUnusedAccountRemovalsBothAnswerExpiredAsync(LoginKind kind)
    {
        await using SignInModeScene scene = await InstallationAsync(kind);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        string oldKey = scene.ApiKey.GetApiKey();
        Microsoft.AspNetCore.Authentication.AuthenticationProperties firstProperties = await StartAsync(scene, kind, oldKey);
        Microsoft.AspNetCore.Authentication.AuthenticationProperties secondProperties = await StartAsync(scene, kind, oldKey);

        var firstLookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keyChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstInsertedAccount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSessionSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSessionSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSessionRevoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSessionRevoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReadyToDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReadyToDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int firstLoads = 0;
        int secondLoads = 0;
        int firstSaved = 0;
        int secondSaved = 0;
        int firstRevoked = 0;
        int secondRevoked = 0;
        int firstReady = 0;
        int secondReady = 0;
        int firstAttemptedDelete = 0;
        int secondAttemptedDelete = 0;
        ExternalSignInService firstSignIns = SignIns(
            scene,
            new AccountInsertGate(onSaved: () => firstInsertedAccount.TrySetResult()),
            new CleanupCommandGate
            {
                ReaderStarting = async (command, cancellationToken) =>
                {
                    if (IsAccountDelete(command.CommandText) && Volatile.Read(ref firstRevoked) == 1)
                    {
                        Interlocked.Exchange(ref firstAttemptedDelete, 1);
                        if (Interlocked.Exchange(ref firstReady, 1) == 0)
                        {
                            firstReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await secondReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                },
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsAccountSelect(command.CommandText))
                    {
                        if (Interlocked.Increment(ref firstLoads) == 1)
                        {
                            firstLookedUp.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await keyChanged.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                        else if (Volatile.Read(ref firstRevoked) == 1 && Interlocked.Exchange(ref firstReady, 1) == 0)
                        {
                            firstReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await secondReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                    else if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        firstSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionUpdate(command.CommandText) && Interlocked.Exchange(ref firstRevoked, 1) == 0)
                    {
                        firstSessionRevoked.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await secondSessionRevoked.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryStarting = async (command, cancellationToken) =>
                {
                    if (IsAccountDelete(command.CommandText) && Volatile.Read(ref firstRevoked) == 1)
                    {
                        Interlocked.Exchange(ref firstAttemptedDelete, 1);
                        if (Interlocked.Exchange(ref firstReady, 1) == 0)
                        {
                            firstReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await secondReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        firstSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionUpdate(command.CommandText) && Interlocked.Exchange(ref firstRevoked, 1) == 0)
                    {
                        firstSessionRevoked.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await secondSessionRevoked.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });
        ExternalSignInService secondSignIns = SignIns(
            scene,
            new AccountInsertGate(onSaving: () => firstInsertedAccount.Task.WaitAsync(_waitLimit)),
            new CleanupCommandGate
            {
                ReaderStarting = async (command, cancellationToken) =>
                {
                    if (IsAccountDelete(command.CommandText) && Volatile.Read(ref secondRevoked) == 1)
                    {
                        Interlocked.Exchange(ref secondAttemptedDelete, 1);
                        if (Interlocked.Exchange(ref secondReady, 1) == 0)
                        {
                            secondReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await firstReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                },
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsAccountSelect(command.CommandText))
                    {
                        if (Interlocked.Increment(ref secondLoads) == 1)
                        {
                            secondLookedUp.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await keyChanged.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                        else if (Volatile.Read(ref secondRevoked) == 1 && Interlocked.Exchange(ref secondReady, 1) == 0)
                        {
                            secondReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await firstReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                    else if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionUpdate(command.CommandText) && Interlocked.Exchange(ref secondRevoked, 1) == 0)
                    {
                        secondSessionRevoked.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstSessionRevoked.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryStarting = async (command, cancellationToken) =>
                {
                    if (IsAccountDelete(command.CommandText) && Volatile.Read(ref secondRevoked) == 1)
                    {
                        Interlocked.Exchange(ref secondAttemptedDelete, 1);
                        if (Interlocked.Exchange(ref secondReady, 1) == 0)
                        {
                            secondReadyToDelete.TrySetResult();
                            // TaskCompletionSource.Task takes no token
                            await firstReadyToDelete.Task.WaitAsync(_waitLimit, cancellationToken);
                        }
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionUpdate(command.CommandText) && Interlocked.Exchange(ref secondRevoked, 1) == 0)
                    {
                        secondSessionRevoked.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstSessionRevoked.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });

        Task<HttpContext> firstRun = RunCallbackAsync(kind, scene, firstSignIns, firstProperties, () =>
        {
            firstLookedUp.TrySetResult();
            firstInsertedAccount.TrySetResult();
            firstSessionSaved.TrySetResult();
            firstSessionRevoked.TrySetResult();
            firstReadyToDelete.TrySetResult();
        });
        Task<HttpContext> secondRun = RunCallbackAsync(kind, scene, secondSignIns, secondProperties, () =>
        {
            secondLookedUp.TrySetResult();
            secondSessionSaved.TrySetResult();
            secondSessionRevoked.TrySetResult();
            secondReadyToDelete.TrySetResult();
        });

        await Task.WhenAll(firstLookedUp.Task, secondLookedUp.Task).WaitAsync(_waitLimit);
        Assert.IsType<OkObjectResult>(await scene.Rotation(owner).RegenerateApiKeyAsync());
        Assert.NotEqual(oldKey, scene.ApiKey.GetApiKey());
        keyChanged.TrySetResult();

        HttpContext[] callbacks = await Task.WhenAll(firstRun, secondRun).WaitAsync(_waitLimit);
        string expired = OidcEvents.FailureLocation("expired", returnToSetup: false);
        Assert.Equal(expired, callbacks[0].Response.Headers.Location.ToString());
        Assert.Equal(expired, callbacks[1].Response.Headers.Location.ToString());
        Assert.True(
            firstAttemptedDelete == 1 && secondAttemptedDelete == 1,
            $"both sign-ins must attempt to remove the unused account (saved={firstSaved}/{secondSaved}, revoked={firstRevoked}/{secondRevoked}, deleted={firstAttemptedDelete}/{secondAttemptedDelete})");
        (List<string> accounts, int liveSessions) = await scene.LeftoverAccountsAsync();
        Assert.Equal(["owner"], accounts);
        Assert.Equal(0, liveSessions);
    }

    [Theory]
    [InlineData(LoginKind.GitHub)]
    [InlineData(LoginKind.CustomOidc)]
    public async Task SecondCallbackReadingAfterFirstInsertDuringAKeyChangeLeavesNoAccountAsync(LoginKind kind)
    {
        await using SignInModeScene scene = await InstallationAsync(kind);
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);
        string oldKey = scene.ApiKey.GetApiKey();
        Microsoft.AspNetCore.Authentication.AuthenticationProperties firstProperties = await StartAsync(scene, kind, oldKey);
        Microsoft.AspNetCore.Authentication.AuthenticationProperties secondProperties = await StartAsync(scene, kind, oldKey);

        var firstLookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keyChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstInsertedAccount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSessionSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        int firstLoads = 0;
        int secondLoads = 0;
        int firstSaved = 0;
        int secondSaved = 0;
        ExternalSignInService firstSignIns = SignIns(
            scene,
            new AccountInsertGate(onSaved: () => firstInsertedAccount.TrySetResult()),
            new CleanupCommandGate
            {
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsAccountSelect(command.CommandText) && Interlocked.Increment(ref firstLoads) == 1)
                    {
                        firstLookedUp.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await keyChanged.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                    else if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref firstSaved, 1) == 0)
                    {
                        // TaskCompletionSource.Task takes no token
                        await secondSessionSaved.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });
        ExternalSignInService secondSignIns = SignIns(
            scene,
            new AccountInsertGate(),
            new CleanupCommandGate
            {
                ReaderStarting = async (command, cancellationToken) =>
                {
                    // Passed the key check before the key changes, then reads the row only after the first insert commits.
                    if (IsAccountSelect(command.CommandText) && Interlocked.Increment(ref secondLoads) == 1)
                    {
                        secondReady.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstInsertedAccount.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                ReaderFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstFinished.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                },
                NonQueryFinished = async (command, cancellationToken) =>
                {
                    if (IsSessionInsert(command.CommandText) && Interlocked.Exchange(ref secondSaved, 1) == 0)
                    {
                        secondSessionSaved.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await firstFinished.Task.WaitAsync(_waitLimit, cancellationToken);
                    }
                }
            });

        Task<HttpContext> firstRun = RunCallbackAsync(kind, scene, firstSignIns, firstProperties, () =>
        {
            firstLookedUp.TrySetResult();
            firstInsertedAccount.TrySetResult();
            firstFinished.TrySetResult();
        });
        Task<HttpContext> secondRun = RunCallbackAsync(kind, scene, secondSignIns, secondProperties, () =>
        {
            secondReady.TrySetResult();
            secondSessionSaved.TrySetResult();
        });

        await Task.WhenAll(firstLookedUp.Task, secondReady.Task).WaitAsync(_waitLimit);
        Assert.IsType<OkObjectResult>(await scene.Rotation(owner).RegenerateApiKeyAsync());
        Assert.NotEqual(oldKey, scene.ApiKey.GetApiKey());
        keyChanged.TrySetResult();

        await firstRun.WaitAsync(_waitLimit);
        firstFinished.TrySetResult();
        await secondRun.WaitAsync(_waitLimit);

        Assert.True(firstSaved == 1 && secondSaved == 1, $"expected both session inserts (first={firstSaved}, second={secondSaved})");
        (List<string> accounts, int liveSessions) = await scene.LeftoverAccountsAsync();
        Assert.Equal(["owner"], accounts);
        Assert.Equal(0, liveSessions);
    }

    private static Task<SignInModeScene> InstallationAsync(LoginKind kind)
        => SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            OidcSettings login = SignInWhileItsAccountIsDeletedTests.Service(kind);
            login.AllowedSubjects.Add(Subject);
            access.Mode = AccountMode.ApiKeyOidc;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
            access.Logins.Add(login);
        });

    private static async Task<Microsoft.AspNetCore.Authentication.AuthenticationProperties> StartAsync(
        SignInModeScene scene, LoginKind kind, string apiKey)
    {
        ActionResult<OidcStartResponse> started = await scene.Controller<AccessController>(null)
            .StartLoginAsync(new LoginStartRequest { LoginId = AccessService.LoginId(kind), ApiKey = apiKey });
        string url = Assert.IsType<OidcStartResponse>(Assert.IsType<OkObjectResult>(started.Result).Value).Url;
        string token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        ChallengeResult challenge = Assert.IsType<ChallengeResult>(
            scene.Controller<AccessController>(null).GetOidcChallenge(token));
        return challenge.Properties!;
    }

    private static ExternalSignInService SignIns(
        SignInModeScene scene, AccountInsertGate insertGate, CleanupCommandGate commandGate)
    {
        TestDbContextFactory contexts = SignInWhileItsAccountIsDeletedTests.Stopping(scene, insertGate, commandGate);
        ISignalRNotificationService notifications = scene.App.GetRequiredService<ISignalRNotificationService>();
        var sessions = new SessionService(
            contexts,
            scene.ApiKey,
            NullLogger<SessionService>.Instance,
            scene.State,
            notifications,
            scene.App.GetRequiredService<IConfiguration>());
        return SocialLoginTests.NewSignIns(scene.Access, contexts, sessions, notifications);
    }

    private static async Task<HttpContext> RunCallbackAsync(
        LoginKind kind,
        SignInModeScene scene,
        ExternalSignInService signIns,
        Microsoft.AspNetCore.Authentication.AuthenticationProperties properties,
        Action releaseWaiters)
    {
        try
        {
            return await ExternalSignInDatabaseOutageTests.CallbackAsync(
                kind, scene.Access, signIns, properties, scene.App, cookie: null, subject: Subject);
        }
        finally
        {
            releaseWaiters();
        }
    }

    private static bool IsAccountSelect(string commandText)
        => commandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)
            && commandText.Contains("FROM \"UserAccounts\"", StringComparison.Ordinal);

    private static bool IsAccountDelete(string commandText)
        => commandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal);

    private static bool IsSessionInsert(string commandText)
        => commandText.Contains("INSERT INTO \"UserSessions\"", StringComparison.Ordinal);

    private static bool IsSessionUpdate(string commandText)
        => commandText.Contains("UPDATE \"UserSessions\"", StringComparison.Ordinal);

    private sealed class AccountInsertGate(Func<Task>? onSaving = null, Action? onSaved = null) : SaveChangesInterceptor
    {
        private bool _added;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _added = saving.Context?.ChangeTracker.Entries<UserAccount>().Any(entry => entry.State == EntityState.Added) == true;
            if (_added && onSaving is not null)
            {
                await onSaving();
            }
            return result;
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData saved, int result, CancellationToken cancellationToken = default)
        {
            if (_added)
            {
                _added = false;
                onSaved?.Invoke();
            }
            return base.SavedChangesAsync(saved, result, cancellationToken);
        }
    }
}
