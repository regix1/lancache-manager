using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.DaemonClientConnectionLifecycleTests;

namespace LancacheManager.Tests;

/// <summary>
/// A daemon that refuses a sign-in for a reason it names by code ends the sign-in at once on that reason's key, instead
/// of the 30 s challenge wait and "Check your details and try again". An Epic daemon that is already signed in ends a
/// saved sign-in signed in. A refusal without a known code keeps its old handling.
/// </summary>
public sealed class DaemonCodedSignInRefusalTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("invalid-mode", "errors.prefill.invalidMode", true)]
    [InlineData("invalid-cache-generation", "errors.prefill.invalidCacheGeneration", true)]
    [InlineData("login-in-progress", "errors.prefill.loginInProgress", true)]
    [InlineData("prefill-active", "errors.prefill.prefillActive", true)]
    [InlineData("login-in-progress", "errors.prefill.loginInProgress", false)]
    [InlineData("prefill-active", "errors.prefill.prefillActive", false)]
    public async Task ASavedLoginRefusedForAKnownReasonNamesThatReasonAsync(string code, string stageKey, bool epic)
    {
        using var daemon = new ScriptedDaemon(_ => new Reply(false, code));
        var dispatched = 0;

        var refusal = await Assert.ThrowsAsync<DaemonCommandException>(() => (epic
            ? daemon.Client.ProvideEpicAutoLoginWithDispatchAsync("session", "saved-refresh", () => dispatched++)
            : daemon.Client.ProvideXboxAutoLoginWithDispatchAsync("session", "saved-refresh", () => dispatched++))
            .WaitAsync(Bound));

        Assert.Equal(stageKey, refusal.StageKey);
        Assert.Equal(0, dispatched);
    }

    [Fact]
    public async Task ASavedLoginRefusedWithoutACodeStaysARejectedLoginAsync()
    {
        using var daemon = new ScriptedDaemon(_ => new Reply(false));

        await Assert.ThrowsAsync<DaemonCredentialRejectedException>(() => daemon.Client
            .ProvideEpicAutoLoginWithDispatchAsync("session", "saved-refresh", () => { }).WaitAsync(Bound));
    }

    [Theory]
    [InlineData("prefill-active", true)]
    [InlineData(null, false)]
    public async Task ASavedLoginCredentialRefusedForAKnownReasonNamesThatReasonAsync(string? code, bool coded)
    {
        using var daemon = new ScriptedDaemon(type => type == "get-auto-login-challenge"
            ? new Reply(true, Result:SavedLoginChallenge())
            : new Reply(false, code));
        var dispatched = 0;

        var send = daemon.Client.ProvideEpicAutoLoginWithDispatchAsync("session", "saved-refresh", () => dispatched++)
            .WaitAsync(Bound);

        if (coded)
            Assert.Equal("errors.prefill.prefillActive", (await Assert.ThrowsAsync<DaemonCommandException>(() => send)).StageKey);
        else
            Assert.False(await send);
        Assert.Equal(1, dispatched);
    }

    [Fact]
    public async Task AnEpicDaemonAlreadySignedInTakesTheSavedLoginWithoutItBeingSentAsync()
    {
        using var daemon = new ScriptedDaemon(_ => new Reply(false, "already-logged-in"));
        var dispatched = 0;

        Assert.True(await daemon.Client.ProvideEpicAutoLoginWithDispatchAsync("session", "saved-refresh", () => dispatched++)
            .WaitAsync(Bound));

        Assert.Equal(0, dispatched);
        Assert.Equal(["get-auto-login-challenge"], daemon.Commands);
    }

    [Fact]
    public async Task ALoginRefusedForAKnownReasonEndsTheChallengeWaitAtOnceAsync()
    {
        using var daemon = new ScriptedDaemon(_ => new Reply(false, "prefill-active"));
        var stopwatch = Stopwatch.StartNew();

        var refusal = await Assert.ThrowsAsync<DaemonCommandException>(
            () => daemon.Client.StartLoginAsync(TimeSpan.FromSeconds(30)).WaitAsync(Bound));

        Assert.Equal("errors.prefill.prefillActive", refusal.StageKey);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The refused login took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task ALoginRefusedWithoutACodeStillWaitsForItsChallengeAsync()
    {
        using var daemon = new ScriptedDaemon(_ => new Reply(false));

        Assert.Null(await daemon.Client.StartLoginAsync(TimeSpan.FromSeconds(1)).WaitAsync(Bound));
    }

    [Fact]
    public async Task ALogInRefusedForAKnownReasonAnswersWithThatReasonAtOnceAsync()
    {
        using var daemon = new ScriptedDaemon(type => type switch
        {
            "login" => new Reply(false, "prefill-active"),
            "status" => new Reply(true, Result:Status(loggedIn: false)),
            _ => new Reply(true)
        });
        var (service, session) = await CreateServiceAsync(daemon.Client);
        var controller = CreateController(service);
        var stopwatch = Stopwatch.StartNew();

        var result = await controller.StartLoginAsync(new PersistentLoginRequest
        {
            Service = PrefillPlatform.Steam,
            SessionId = session.Id
        }, CancellationToken.None).WaitAsync(Bound);

        var refusal = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("errors.prefill.prefillActive", Assert.IsType<ErrorResponse>(refusal.Value).StageKey);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The refused Log in took {stopwatch.Elapsed}.");
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    [Fact]
    public async Task ASavedSignInWhoseCredentialIsRefusedForAKnownReasonEndsOnThatReasonAsync()
    {
        using var daemon = new ScriptedDaemon(type => type switch
        {
            "status" => new Reply(true, Result:Status(loggedIn: false)),
            "get-auto-login-challenge" => new Reply(true, Result:SavedLoginChallenge()),
            "provide-auto-login" => new Reply(false, "prefill-active"),
            _ => new Reply(true)
        });
        var (service, session) = await CreateServiceAsync(daemon.Client);

        var refusal = await Assert.ThrowsAsync<DaemonCommandException>(() => StartSavedSignInAsync(service, session));

        Assert.Equal("errors.prefill.prefillActive", refusal.StageKey);
        Assert.Equal("errors.prefill.prefillActive", session.LastLoginFailureKey);
        Assert.Equal("errors.prefill.prefillActive", service.GetLoginEnding(session, session.LoginAttempt)?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    [Fact]
    public async Task ASavedSignInWhoseHostCannotBeReachedKeepsTheKeyAndContextAsync()
    {
        var context = new Dictionary<string, object?> { ["host"] = "api.epicgames.dev" };
        var hostFailure = new ServiceUnavailableException("Could not reach api.epicgames.dev.")
        {
            StageKey = "errors.http.hostUnreachable",
            Context = context
        };
        Guid? operationId = null;
        DaemonSession? activeSession = null;
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, ThrowingLoginClient>();
        ((ThrowingLoginClient)(object)client).Configure(hostFailure, () => operationId = activeSession?.LoginOperationId);
        var tracker = new UnifiedOperationTracker(
            new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);
        OperationInfo? completedOperation = null;
        tracker.OperationCompleting += completed =>
        {
            if (completed.Id == operationId) completedOperation = completed;
        };
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client, tracker);
        activeSession = session;

        ServiceUnavailableException refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(() => StartSavedSignInAsync(service, session));

        Assert.Equal("errors.http.hostUnreachable", refusal.StageKey);
        Assert.Equal("api.epicgames.dev", refusal.Context?["host"]);
        Assert.Equal("errors.http.hostUnreachable", session.LastLoginFailureKey);
        Assert.Equal("api.epicgames.dev", session.LastLoginFailure?.Context["host"]);
        PrefillLoginEnding ending = Assert.IsType<PrefillLoginEnding>(service.GetLoginEnding(session, session.LoginAttempt));
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("errors.http.hostUnreachable", ending.StageKey);
        Assert.Equal("api.epicgames.dev", ending.Context?["host"]);
        Assert.NotNull(completedOperation);
        Assert.Equal(OperationStatus.Failed, completedOperation.Status);
        Assert.Equal("errors.http.hostUnreachable", completedOperation.FailureReason?.StageKey);
        Assert.Equal("api.epicgames.dev", completedOperation.FailureReason?.Context["host"]);
    }

    [Fact]
    public async Task ClearingTheFailureKeyClearsItsContextAsync()
    {
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, UnansweredChallengeClient>();
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client);
        session.LastLoginFailure = new RunWarning(
            "errors.http.hostUnreachable",
            new Dictionary<string, object?> { ["host"] = "api.epicgames.dev" });

        await StartSavedSignInAsync(service, session);

        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailure);
        AssertRefusedSignIn(service, session);
    }

    [Fact]
    public async Task AControllerFailureAnswerCarriesTheFailureKeyAndContextAsync()
    {
        var refusal = new DaemonCommandException("prefill-active")
        {
            Context = new Dictionary<string, object?> { ["host"] = "api.epicgames.dev" }
        };
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, ThrowingLoginClient>();
        ((ThrowingLoginClient)(object)client).Configure(refusal);
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client);
        PersistentPrefillController controller = CreateController(service);

        ActionResult<CredentialChallenge> result = await controller.StartLoginAsync(new PersistentLoginRequest
        {
            Service = PrefillPlatform.Steam,
            SessionId = session.Id
        }, CancellationToken.None).WaitAsync(Bound);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        ErrorResponse body = Assert.IsType<ErrorResponse>(badRequest.Value);
        Assert.Equal("errors.prefill.prefillActive", body.StageKey);
        Assert.Equal("api.epicgames.dev", body.Context?["host"]);
    }

    [Fact]
    public async Task ASavedSignInWhoseCredentialIsRefusedWithoutACodeKeepsTheRefusedSignInAsync()
    {
        using var daemon = new ScriptedDaemon(type => type switch
        {
            "status" => new Reply(true, Result:Status(loggedIn: false)),
            "get-auto-login-challenge" => new Reply(true, Result:SavedLoginChallenge()),
            "provide-auto-login" => new Reply(false),
            _ => new Reply(true)
        });
        var (service, session) = await CreateServiceAsync(daemon.Client);

        await StartSavedSignInAsync(service, session);

        AssertRefusedSignIn(service, session);
    }

    [Fact]
    public async Task ASteamSavedSignInThatCannotReachSteamNamesTheLostSteamConnectionAsync()
    {
        IDaemonClient client = RejectingClient(() => Task.FromResult<DaemonStatus?>(
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "auth-lost" }));
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client);

        await StartSavedSignInAsync(service, session);

        Assert.Equal("errors.steam.connectionFailed", session.LastLoginFailureKey);
        Assert.Equal("errors.steam.connectionFailed", service.GetLoginEnding(session, session.LoginAttempt)?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
        (_, ErrorResponse? refusal) = await service.ResolveStartWithoutChallengeAsync(session, loginCommandDispatched: true);
        Assert.Equal("errors.steam.connectionFailed", refusal?.StageKey);
    }

    // A login Steam refuses leaves no code on the status, and a status that cannot be read says nothing about Steam.
    [Theory]
    [InlineData(null)]
    [InlineData("login-failed")]
    [InlineData("no-status")]
    [InlineData("silent")]
    [InlineData("socket-lost")]
    public async Task ASteamSavedSignInRejectedForAnotherReasonKeepsTheRefusedSignInAsync(string? answer)
    {
        IDaemonClient client = RejectingClient(() => answer switch
        {
            "no-status" => Task.FromResult<DaemonStatus?>(null),
            "silent" => Task.FromException<DaemonStatus?>(
                new OperationCanceledException("The daemon did not answer status in time.", new TimeoutException())),
            "socket-lost" => Task.FromException<DaemonStatus?>(new IOException("The daemon connection closed.")),
            _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login", ErrorCode = answer })
        });
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client);

        await StartSavedSignInAsync(service, session);

        AssertRefusedSignIn(service, session);
    }

    [Theory]
    [InlineData(PrefillPlatform.Epic)]
    [InlineData(PrefillPlatform.Xbox)]
    public async Task AnotherStoresRejectedSavedSignInNamesNoSteamConnectionAsync(PrefillPlatform platform)
    {
        IDaemonClient client = RejectingClient(() => Task.FromResult<DaemonStatus?>(
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "auth-lost" }));
        (SavedLoginDaemon service, DaemonSession session) = await CreateServiceAsync(client);
        service.SignInPlatform = platform;

        await StartSavedSignInAsync(service, session);

        AssertRefusedSignIn(service, session);
    }

    [Fact]
    public async Task ASavedSignInWhoseChallengeNeverComesKeepsTheRefusedSignInAsync()
    {
        var client = DispatchProxy.Create<IDaemonClient, UnansweredChallengeClient>();
        var (service, session) = await CreateServiceAsync(client);

        await StartSavedSignInAsync(service, session);

        AssertRefusedSignIn(service, session);
    }

    [Fact]
    public async Task ASavedSignInToAnEpicDaemonThatIsAlreadySignedInEndsSignedInAsync()
    {
        // The daemon finishes its own sign-in between the saved sign-in's first status read and its challenge.
        var signedIn = false;
        Reply Answer(string type)
        {
            switch (type)
            {
                case "status":
                    return new Reply(true, Result:Status(Volatile.Read(ref signedIn)));
                case "get-auto-login-challenge":
                    Volatile.Write(ref signedIn, true);
                    return new Reply(false, "already-logged-in");
                default:
                    return new Reply(true);
            }
        }
        using var daemon = new ScriptedDaemon(Answer);
        var (service, session) = await CreateServiceAsync(daemon.Client);

        await StartSavedSignInAsync(service, session);

        Assert.Equal(DaemonAuthState.Authenticated, session.AuthState);
        Assert.Null(session.LastLoginFailureKey);
        Assert.Null(session.LastLoginFailureMessage);
        Assert.Contains("get-auto-login-challenge", daemon.Commands);
        Assert.DoesNotContain("provide-auto-login", daemon.Commands);
        // The one cancel-login is the clear every saved sign-in sends before it starts; none follows the challenge.
        Assert.Single(daemon.Commands, command => command == "cancel-login");
        Assert.True(
            daemon.Commands.ToList().IndexOf("cancel-login") < daemon.Commands.ToList().IndexOf("get-auto-login-challenge"),
            string.Join(", ", daemon.Commands));
    }

    // A reread during Steam's phone wait is answered with that wait only after a challenge of the wait was answered: the
    // phone approval, or a code asked beside it. Another credential answered while the wait runs, such as a stale
    // password challenge, is not a phone approval, so its id never becomes one.
    [Theory]
    [InlineData("device-confirmation", false, true)]
    [InlineData("2fa", true, true)]
    [InlineData("password", false, false)]
    public async Task AReadAfterAConfirmRebuildsThePhoneWaitOnlyFromAChallengeOfTheWaitAsync(
        string credentialType, bool duringPhoneApproval, bool rebuilt)
    {
        var (service, session) = await CreateServiceAsync(DispatchProxy.Create<IDaemonClient, NullReturningProxy>());
        var consumed = new CredentialChallenge
        {
            ChallengeId = "consumed-challenge",
            CredentialType = credentialType,
            DuringPhoneApproval = duringPhoneApproval
        };
        session.AuthState = DaemonAuthState.DeviceConfirmationRequired;
        session.LoginExpiresAtUtc = DateTime.UtcNow.AddMinutes(5);
        session.PendingLoginChallenge = consumed;
        await service.ProvideCredentialAsync(session.Id, consumed, "confirmed").WaitAsync(Bound);

        var answer = await CreateController(service).GetChallengeAsync(PrefillPlatform.Steam, session.Id).WaitAsync(Bound);

        if (rebuilt)
        {
            var wait = Assert.IsType<CredentialChallenge>(Assert.IsType<OkObjectResult>(answer.Result).Value);
            Assert.Equal("device-confirmation", wait.CredentialType);
            Assert.Equal("consumed-challenge", wait.ChallengeId);
        }
        else
        {
            Assert.IsType<NoContentResult>(answer.Result);
        }
    }

    /// <summary>The refused sign-in as it ends today: no failure key, so its ending names the refused sign-in.</summary>
    private static void AssertRefusedSignIn(SavedLoginDaemon service, DaemonSession session)
    {
        Assert.Null(session.LastLoginFailureKey);
        Assert.Equal("Integration login was rejected by the daemon.", session.LastLoginFailureMessage);
        Assert.Equal("prefill.auth.signInRefused", service.GetLoginEnding(session, session.LoginAttempt)?.StageKey);
        Assert.Equal(DaemonAuthState.NotAuthenticated, session.AuthState);
    }

    private static Task<CredentialChallenge?> StartSavedSignInAsync(SavedLoginDaemon service, DaemonSession session)
        => service.ReusePersistentIntegrationLoginAsync(
            session.Id,
            null,
            () => { },
            Guid.NewGuid(),
            lease: new IntegrationLease(service, 0, null, () => { }, () => { })).WaitAsync(Bound);

    private static JsonElement Status(bool loggedIn)
        => JsonSerializer.SerializeToElement(new { isLoggedIn = loggedIn, isInitialized = true });

    internal static JsonElement SavedLoginChallenge()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(false);
        byte[] publicKey = [4, .. parameters.Q.X!, .. parameters.Q.Y!];
        return JsonSerializer.SerializeToElement(new
        {
            challengeId = "saved-login-challenge",
            credentialType = "refreshToken",
            serverPublicKey = Convert.ToBase64String(publicKey)
        });
    }

    private static async Task<(SavedLoginDaemon Service, DaemonSession Session)> CreateServiceAsync(
        IDaemonClient client,
        IUnifiedOperationTracker? operationTracker = null)
    {
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"coded_sign_in_refusal_{Guid.NewGuid():N}")
            .Options);
        var sessionService = new PrefillSessionService(database, NullLogger<PrefillSessionService>.Instance);
        var service = new SavedLoginDaemon(
            DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
            new ConfigurationBuilder().Build(),
            DispatchProxy.Create<IPathResolver, NullReturningProxy>(),
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            sessionService,
            new PrefillCacheService(database, NullLogger<PrefillCacheService>.Instance),
            operationTracker ?? new UnifiedOperationTracker(
                new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance));
        var session = new DaemonSession
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
            Status = DaemonSessionStatus.Active,
            IsPersistent = true,
            AuthState = DaemonAuthState.NotAuthenticated,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(30),
            Client = client
        };
        service.InjectSession(session);
        await sessionService.CreateSessionAsync(
            session.Id, session.UserId, $"container-{session.Id}", $"steam-{session.Id}", session.ExpiresAt, DateTime.UtcNow);
        return (service, session);
    }

    private static PersistentPrefillController CreateController(SavedLoginDaemon daemon)
    {
        var database = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"coded_sign_in_refusal_controller_{Guid.NewGuid():N}")
            .Options);
        var controller = new PersistentPrefillController(
            new DaemonLookup { Daemons = { daemon } },
            DispatchProxy.Create<IStateService, NullReturningProxy>(),
            new PrefillCacheService(database, NullLogger<PrefillCacheService>.Instance),
            NullLogger<PersistentPrefillController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Items["Session"] = new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Admin };
        return controller;
    }

    /// <summary>
    /// A persistent daemon service whose saved sign-in sends the saved login the way the Epic service does
    /// (<c>EpicPrefillDaemonService.ReuseIntegrationLoginAsync</c>), without the Epic account store behind it.
    /// </summary>
    private sealed class SavedLoginDaemon : TestableSteamDaemonService
    {
        public SavedLoginDaemon(
            ISignalRNotificationService notifications,
            IConfiguration configuration,
            IPathResolver pathResolver,
            IStateService stateService,
            PrefillSessionService sessionService,
            PrefillCacheService cacheService,
            IUnifiedOperationTracker operationTracker)
            : base(NullLogger<SteamDaemonService>.Instance, notifications, configuration, pathResolver, stateService,
                sessionService, cacheService, new StaticOptionsMonitor<PrefillNetworkOptions>(new PrefillNetworkOptions()),
                operationTracker: operationTracker)
        {
        }

        public PrefillPlatform SignInPlatform { get; set; } = PrefillPlatform.Steam;

        protected override PrefillPlatform Platform => SignInPlatform;

        public override IntegrationLoginAvailability GetIntegrationLoginAvailability(Guid? accountId, IntegrationCaller? caller = null)
            => new(true, null, null);

        protected override Task<bool> ReuseIntegrationLoginAsync(
            DaemonSession session,
            Guid? accountId,
            Action onCommandDispatched,
            CancellationToken cancellationToken,
            IntegrationLease? lease = null)
            => session.Client.ProvideEpicAutoLoginWithDispatchAsync(session.Id, "saved-refresh", onCommandDispatched, cancellationToken);
    }

    private static IDaemonClient RejectingClient(Func<Task<DaemonStatus?>> statusAfterLogin)
    {
        IDaemonClient client = DispatchProxy.Create<IDaemonClient, RejectedLoginClient>();
        ((RejectedLoginClient)(object)client).StatusAfterLogin = statusAfterLogin;
        return client;
    }

    /// <summary>A daemon that takes the saved login, does not sign in with it, and then answers the given status.</summary>
    private class RejectedLoginClient : NullReturningProxy
    {
        private bool _loginSent;

        public Func<Task<DaemonStatus?>> StatusAfterLogin { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IDaemonClient.CancelLoginWithOutcomeAsync):
                    return Task.FromResult(true);
                case nameof(IDaemonClient.ProvideEpicAutoLoginWithDispatchAsync):
                    _loginSent = true;
                    return Task.FromResult(false);
                case nameof(IDaemonClient.GetStatusAsync):
                    return _loginSent
                        ? StatusAfterLogin()
                        : Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });
                default:
                    return base.Invoke(targetMethod, args);
            }
        }
    }

    /// <summary>A daemon whose saved-login challenge never arrives: the client answers the saved login as not taken.</summary>
    private class UnansweredChallengeClient : NullReturningProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IDaemonClient.CancelLoginWithOutcomeAsync) => Task.FromResult(true),
            nameof(IDaemonClient.ProvideEpicAutoLoginWithDispatchAsync) => Task.FromResult(false),
            _ => base.Invoke(targetMethod, args)
        };
    }

    /// <summary>A daemon client whose sign-in call throws a configured exception.</summary>
    private class ThrowingLoginClient : NullReturningProxy
    {
        private Exception _failure = null!;
        private Action? _beforeThrow;

        public void Configure(Exception failure, Action? beforeThrow = null)
        {
            _failure = failure;
            _beforeThrow = beforeThrow;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IDaemonClient.CancelLoginWithOutcomeAsync):
                    return Task.FromResult(true);
                case nameof(IDaemonClient.GetStatusAsync):
                    return Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "awaiting-login" });
                case nameof(IDaemonClient.ProvideEpicAutoLoginWithDispatchAsync):
                    _beforeThrow?.Invoke();
                    return Task.FromException<bool>(_failure);
                case nameof(IDaemonClient.StartLoginAsync):
                case nameof(IDaemonClient.StartLoginWithDispatchAsync):
                    _beforeThrow?.Invoke();
                    return Task.FromException<CredentialChallenge?>(_failure);
                default:
                    return base.Invoke(targetMethod, args);
            }
        }
    }

}
