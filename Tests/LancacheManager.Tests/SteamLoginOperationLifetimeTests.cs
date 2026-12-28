using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using LancacheManager.Middleware;
using Microsoft.Extensions.Logging.Abstractions;
using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// The Steam sign-in outlives the request that started it, but authentication is not a depot-mapping
/// run. These tests pin that failed and canceled sign-ins leave the login guard clear without ever
/// registering a mapping operation.
/// </summary>
public sealed class SteamLoginOperationLifetimeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "lcm-steam-login", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SignInThatFails_LeavesNoRunningOperationAsync()
    {
        var tracker = CreateTracker();
        var service = CreateService(tracker);

        // No Steam client is wired up, so the credentials poll throws before it can reach Steam.
        var result = await service.AuthenticateAsync("account", "password");

        Assert.False(result.Success);
        Assert.Null(result.OperationId);
        Assert.Empty(tracker.GetActiveOperations(OperationType.DepotMapping));

        var ending = service.GetIntegrationLoginEnding(new IntegrationCaller(null, null, false), Assert.IsType<Guid>(result.AttemptId));
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Failed, ending.Status);
        Assert.Equal("modals.steamAuth.errors.authenticationFailed", ending.StageKey);
        Assert.Equal(ending.StageKey, result.StageKey);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SignInThatCannotConnect_RecordsHostUnreachableEndingAsync(bool timedOut, bool withTypedCode)
    {
        UnifiedOperationTracker tracker = CreateTracker();
        SteamKit2Service service = CreateService(tracker);
        var caller = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        SteamAuthStorageService storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        SteamConfiguration configuration = SteamConfiguration.Create(config => config.WithDirectoryFetch(false));
        var client = new SteamClient(configuration);
        // Leave _initialized false so PollCredentialsWithRetryAsync keeps this never-connecting client.
        SetPrivateField(service, "_steamClient", client);

        Guid? attemptId = null;
        string? twoFactorCode = null;
        if (withTypedCode)
        {
            IntegrationLogin login = await storage.BeginIntegrationLoginAsync(caller);
            attemptId = login.AttemptId;
            twoFactorCode = "12345";
            SetPrivateField(service, "_hasPendingLoginOwner", true);
            SetPrivateField<string?>(service, "_pendingLoginUsername", "account");
        }

        Task<SteamKit2Service.AuthenticationResult> signIn = service.AuthenticateAsync(
            "account",
            "password",
            twoFactorCode: twoFactorCode,
            caller: caller,
            attemptId: attemptId);

        try
        {
            int attempts = await FailConnectAttemptsAsync(service, signIn, timedOut);

            SteamKit2Service.AuthenticationResult result = await signIn.WaitAsync(TimeSpan.FromSeconds(10));
            // A server that does not answer is left for another one once; a lost connection is retried without a code only.
            int expectedAttempts = timedOut ? 2 : withTypedCode ? 1 : 3;
            Assert.Equal(expectedAttempts, attempts);
            Assert.False(result.Success);
            Assert.Equal("errors.http.hostUnreachable", result.StageKey);
            Assert.NotNull(result.Context);
            Assert.Equal("Steam", result.Context!["host"]);

            Guid recordedAttemptId = Assert.IsType<Guid>(result.AttemptId);
            IntegrationLoginEnding? ending = service.GetIntegrationLoginEnding(caller, recordedAttemptId);
            Assert.NotNull(ending);
            Assert.Equal(OperationStatus.Failed, ending!.Status);
            Assert.Equal("errors.http.hostUnreachable", ending.StageKey);
            Assert.NotNull(ending.Context);
            Assert.Equal("Steam", ending.Context!["host"]);
        }
        finally
        {
            client.Disconnect();
        }
    }

    [Fact]
    public async Task SignInThatFails_LetsTheNextSignInStartAsync()
    {
        var tracker = CreateTracker();
        var service = CreateService(tracker);

        var first = await service.AuthenticateAsync("account", "password");
        var second = await service.AuthenticateAsync("account", "password");

        // A guard left set would refuse every later sign-in with the in-progress message.
        Assert.False(first.Success);
        Assert.False(second.Success);
        Assert.Null(first.OperationId);
        Assert.Null(second.OperationId);
        Assert.Empty(tracker.GetActiveOperations(OperationType.DepotMapping));
        Assert.Equal(0, GetPrivateField<int>(service, "_loginActive"));
    }

    /// <summary>
    /// Closing the login modal ends the sign-in. The poll deliberately ignores the request's abort
    /// signal, so this explicit call is the only thing that can stop a wait that runs for minutes
    /// while the user finds their phone.
    /// </summary>
    [Fact]
    public async Task CancelLogin_EndsASignInThatIsStillWaitingAsync()
    {
        var tracker = CreateTracker();
        // Held, so the sign-in parks on the session gate the way it parks on a phone confirmation.
        var service = CreateService(tracker, new SemaphoreSlim(0, 1));

        var signIn = service.AuthenticateAsync("account", "password");
        await WaitForActiveSignInAsync(service);

        service.CancelLogin();

        var result = await signIn.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(result.Success);
        Assert.Equal("Sign-in was canceled.", result.Message);
        Assert.Null(result.OperationId);
        Assert.Empty(tracker.GetActiveOperations(OperationType.DepotMapping));

        var ending = service.GetIntegrationLoginEnding(new IntegrationCaller(null, null, false), Assert.IsType<Guid>(result.AttemptId));
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.steam.signInCanceled", ending.StageKey);
    }

    /// <summary>
    /// Deleting the account that started a pending Steam sign-in ends that sign-in as canceled at once, records one
    /// canceled ending, and lets another account start a sign-in immediately.
    /// </summary>
    [Fact]
    public async Task DeletingAnAccountEndsItsRunningSignInAndLetsAnotherSignInStartAsync()
    {
        SteamKit2Service service = CreateService(CreateTracker(), new SemaphoreSlim(0, 1));
        SteamAuthStorageService storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        // CreateService skips the constructor, so connect the store event the same way the constructor does.
        storage.PendingLoginDropped += typeof(SteamKit2Service)
            .GetMethod("CancelDroppedLogin", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<IntegrationLogin>>(service);
        var deleted = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var other = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        Task<SteamKit2Service.AuthenticationResult> signIn = service.AuthenticateAsync("account", "password", caller: deleted);
        await WaitForActiveSignInAsync(service);
        Guid attemptId = GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;
        await storage.ClearAccountLoginsAsync(new HashSet<Guid> { deleted.AccountId!.Value }, CancellationToken.None);

        IntegrationAccess during = service.GetIntegrationAccess(other);
        IntegrationLoginEnding? ending = service.GetIntegrationLoginEnding(deleted, attemptId);
        Task<SteamKit2Service.AuthenticationResult> otherSignIn = service.AuthenticateAsync("other", "password", caller: other);

        Assert.True(during.CanSignIn);
        Assert.Null(during.OwnershipReason);
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.steam.signInCanceled", ending.StageKey);
        SteamKit2Service.AuthenticationResult oldResult = await signIn.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(oldResult.Success);
        Assert.Equal("errors.steam.signInCanceled", oldResult.StageKey);

        service.CancelLogin();
        SteamKit2Service.AuthenticationResult otherResult = await otherSignIn.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(otherResult.Success);
        Assert.Equal("errors.steam.signInCanceled", otherResult.StageKey);
        Assert.True(service.GetIntegrationAccess(other).CanSignIn);
    }

    /// <summary>
    /// A cancel from another tab reads as a cancel from the moment the sign-in stops counting as running, not only once
    /// the canceled sign-in has unwound. The sign-in is parked in its own cancel log line, so the read lands in between.
    /// </summary>
    [Fact]
    public async Task ACancelIsReadableBeforeTheCanceledSignInHasUnwoundAsync()
    {
        var service = CreateService(CreateTracker(), new SemaphoreSlim(0, 1));
        var inCancelArm = new ManualResetEventSlim();
        var unwind = new ManualResetEventSlim();
        SetPrivateField(service, "_logger", new CapturingLogger<SteamKit2Service>
        {
            OnLogged = entry =>
            {
                if (entry.Message != "Steam sign-in canceled") return;
                inCancelArm.Set();
                unwind.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var caller = new IntegrationCaller(null, null, false);
        var signIn = service.AuthenticateAsync("account", "password");
        await WaitForActiveSignInAsync(service);
        var attemptId = GetPrivateField<IntegrationLogin>(service, "_loginAttempt").AttemptId;

        service.CancelLogin(caller, attemptId);
        Assert.True(inCancelArm.Wait(TimeSpan.FromSeconds(10)));
        var ending = service.GetIntegrationLoginEnding(caller, attemptId);
        unwind.Set();
        await signIn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.steam.signInCanceled", ending.StageKey);
    }

    [Fact]
    public async Task ALogonFailureRecordsAndAnswersTheValuesItsStageKeyReadsAsync()
    {
        var service = CreateService(CreateTracker());
        var caller = new IntegrationCaller(null, null, false);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var login = await storage.BeginIntegrationLoginAsync(caller);
        var context = new Dictionary<string, object?> { ["result"] = "InvalidPassword" };
        var endLogin = typeof(SteamKit2Service).GetMethod("EndLoginAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(endLogin);

        var result = await (Task<SteamKit2Service.AuthenticationResult>)endLogin.Invoke(service,
        [
            login, OperationStatus.Failed, "signalr.steamSession.disconnected",
            new SteamKit2Service.AuthenticationResult { Success = false, Message = "Logon failed" }, context
        ])!;

        var ending = service.GetIntegrationLoginEnding(caller, login.AttemptId);
        Assert.NotNull(ending);
        Assert.Equal("InvalidPassword", ending.Context?["result"]);
        Assert.Equal("InvalidPassword", result.Context?["result"]);
    }

    [Fact]
    public async Task AFailedAndACanceledSignInEachAnnounceTheirEndingAsync()
    {
        var failing = CreateService(CreateTracker());
        var failed = await failing.AuthenticateAsync("account", "password");

        var held = CreateService(CreateTracker(), new SemaphoreSlim(0, 1));
        var canceledSignIn = held.AuthenticateAsync("account", "password");
        await WaitForActiveSignInAsync(held);
        held.CancelLogin();
        var canceled = await canceledSignIn.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            new SignalRNotifications.IntegrationLoginEnded(Assert.IsType<Guid>(failed.AttemptId)),
            Assert.Single(SentEndings(failing)).Payload);
        Assert.Equal(
            new SignalRNotifications.IntegrationLoginEnded(Assert.IsType<Guid>(canceled.AttemptId)),
            Assert.Single(SentEndings(held)).Payload);
    }

    private static IEnumerable<CapturedEvent> SentEndings(SteamKit2Service service) =>
        ((RecordingNotifications)(object)GetPrivateField<ISignalRNotificationService>(service, "_notifications"))
            .Events.Where(sent => sent.EventName == SignalREvents.IntegrationLoginEnded);

    /// <summary>
    /// A close arriving after the sign-in already ended must do nothing at all - the modal cannot
    /// tell, and a second cancel that reached the next operation would stop a depot crawl.
    /// </summary>
    [Fact]
    public async Task CancelLogin_AfterTheSignInEnded_DoesNothingAsync()
    {
        var tracker = CreateTracker();
        var service = CreateService(tracker);

        var result = await service.AuthenticateAsync("account", "password");
        service.CancelLogin();

        Assert.Null(result.OperationId);
        Assert.Empty(tracker.GetActiveOperations(OperationType.DepotMapping));
    }

    [Fact]
    public async Task GuardCodeSubmission_FromAnotherAccountCannotAdoptPendingSignInAsync()
    {
        var service = CreateService(CreateTracker());
        var owner = Guid.NewGuid();
        var caller = new IntegrationCaller(owner, Guid.NewGuid(), true);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var login = await storage.BeginIntegrationLoginAsync(caller);
        SetPrivateField(service, "_hasPendingLoginOwner", true);
        SetPrivateField<string?>(service, "_pendingLoginUsername", "steam-user");

        var error = await Assert.ThrowsAsync<ForbiddenException>(() => service.AuthenticateAsync(
            "steam-user",
            "password",
            twoFactorCode: "12345",
            caller: caller with { AccountId = Guid.NewGuid() },
            attemptId: login.AttemptId));

        Assert.Equal("errors.integration.ownedByAnotherAccount", error.StageKey);
        Assert.True(GetPrivateField<bool>(service, "_hasPendingLoginOwner"));
        Assert.Equal(owner, storage.ContinueIntegrationLogin(caller, login.AttemptId).AccountId);
        Assert.True(storage.IsIntegrationLoginCurrent(login));
    }

    [Fact]
    public async Task ABeginThatWaitedForTheStoreDoesNotDisplaceASignInAdmittedMeanwhileAsync()
    {
        var service = CreateService(CreateTracker());
        var caller = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var first = await storage.BeginIntegrationLoginAsync(caller);
        var admissionGate = (SemaphoreSlim)typeof(AuthFileStorageServiceBase<SteamAuthData, PersistedSteamAuthData>)
            .GetField("_admissionGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
        // A prefill lease keeps the store's admission gate; the second sign-in passes the service's check and waits for it.
        await admissionGate.WaitAsync();
        var second = service.AuthenticateAsync("account", "password", caller: caller);
        await Task.Delay(200);
        Assert.False(second.IsCompleted);
        // The first sign-in is admitted meanwhile.
        SetPrivateField(service, "_loginReporter",
            (MappingOperationReporter)RuntimeHelpers.GetUninitializedObject(typeof(MappingOperationReporter)));

        admissionGate.Release();

        var refused = await Assert.ThrowsAsync<ConflictException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("errors.integration.loginInProgress", refused.StageKey);
        Assert.True(storage.IsIntegrationLoginCurrent(first));
    }

    [Fact]
    public async Task ASteamSignInWhoseWindowRunsOutSaysItExpiredAsync()
    {
        var tracker = CreateTracker();
        var service = CreateService(tracker, new SemaphoreSlim(0, 1));
        var caller = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var login = await storage.BeginIntegrationLoginAsync(caller);
        login = storage.SetIntegrationLoginExpiry(login, DateTime.UtcNow.AddSeconds(1));
        SetPrivateField(service, "_hasPendingLoginOwner", true);
        SetPrivateField<string?>(service, "_pendingLoginUsername", "steam-user");

        var result = await service.AuthenticateAsync(
            "steam-user", "password", twoFactorCode: "12345", caller: caller, attemptId: login.AttemptId)
            .WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(result.Success);
        Assert.Equal("errors.integration.attemptExpired", result.StageKey);
    }

    /// <summary>
    /// Steam's phone-approval window running out is answered as a code prompt (the web opens its code box and sends the
    /// attempt id back with the code), so the attempt has to stay alive for that code.
    /// </summary>
    [Fact]
    public async Task APhoneApprovalThatRanOutKeepsTheAttemptForACodeAsync()
    {
        var service = CreateService(CreateTracker(), serviceType: typeof(ExpiredPhoneApprovalService));

        var result = await service.AuthenticateAsync("account", "password");

        var attemptId = Assert.IsType<Guid>(result.AttemptId);
        Assert.True(result.SessionExpired);
        Assert.Equal("twoFactor", service.GetPendingLoginPrompt(attemptId));
        Assert.Null(service.GetIntegrationLoginEnding(new IntegrationCaller(null, null, false), attemptId));
        Assert.Equal(new SignalRNotifications.IntegrationLoginEnded(attemptId), Assert.Single(SentEndings(service)).Payload);
    }

    /// <summary>
    /// The window callback and a trusted logout call <c>CancelLogin()</c> while the attempt still names a sign-in that was
    /// just saved; the save's ending stays.
    /// </summary>
    [Fact]
    public async Task ACancelAfterTheSaveKeepsTheSignInCompletedAsync()
    {
        var service = CreateService(CreateTracker());
        var caller = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var login = await storage.BeginIntegrationLoginAsync(caller);
        SetPrivateField(service, "_loginAttempt", login);

        Assert.True(storage.CompleteIntegrationLogin(
            login,
            new SteamAuthData { Mode = "authenticated", Username = "steam-user", RefreshToken = "token", OwnerAccountId = login.AccountId },
            () => storage.RecordIntegrationLoginEnding(login, new IntegrationLoginEnding(
                login.AttemptId, OperationStatus.Completed, "modals.steamAuth.success.authenticatedAs"))));
        service.CancelLogin();

        var ending = service.GetIntegrationLoginEnding(caller, login.AttemptId);
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Completed, ending.Status);
    }

    /// <summary>Never constructed: the sign-in harness builds the service uninitialized, so the base arguments are unused.</summary>
    private sealed class ExpiredPhoneApprovalService()
        : SteamKit2Service(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!)
    {
        internal override Task<CredentialsAuthPollOutcome> PollCredentialsAuthAsync(
            string username, string password, string? twoFactorCode, string? emailCode,
            bool allowMobileConfirmation, CancellationToken cancellationToken) =>
            Task.FromResult(new CredentialsAuthPollOutcome
            {
                Success = false,
                Result = new SteamKit2Service.AuthenticationResult { Success = false, SessionExpired = true, Message = "Authentication session expired." }
            });
    }

    [Fact]
    public async Task ActiveOwnerRefusalCreatesNoOperationAndDoesNotChangeCredentials()
    {
        var tracker = CreateTracker();
        var service = CreateService(tracker);
        var storage = GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
        var owner = Guid.NewGuid();
        storage.SaveAuthData(new SteamAuthData { OwnerAccountId = owner, Mode = "authenticated", Username = "owner", RefreshToken = "token" });
        var bytes = File.ReadAllBytes(storage.GetCredentialsFilePath());
        var caller = new IntegrationCaller(Guid.NewGuid(), Guid.NewGuid(), true);
        await Assert.ThrowsAsync<ForbiddenException>(() => service.AuthenticateAsync("other", "password", caller: caller));
        Assert.Empty(tracker.GetActiveOperations());
        Assert.Equal(0, GetPrivateField<int>(service, "_loginActive"));
        Assert.Null(GetPrivateField<MappingOperationReporter?>(service, "_loginReporter"));
        Assert.Equal(bytes, File.ReadAllBytes(storage.GetCredentialsFilePath()));
    }

    /// <summary>Polls until the sign-in owns its guard, so the cancel lands mid-flight.</summary>
    internal static async Task WaitForActiveSignInAsync(SteamKit2Service service)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (GetPrivateField<int>(service, "_loginActive") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the sign-in never acquired its guard");
            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    internal static UnifiedOperationTracker CreateTracker()
    {
        var processManager = new ProcessManager(NullLogger<ProcessManager>.Instance);
        return new UnifiedOperationTracker(processManager, NullLogger<UnifiedOperationTracker>.Instance);
    }

    internal SteamKit2Service CreateService(
        IUnifiedOperationTracker tracker,
        SemaphoreSlim? sessionGate = null,
        Type? serviceType = null)
    {
        Directory.CreateDirectory(_root);

        (IPathResolver pathResolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuthStorage) =
            OperationRepairTests.StateParts(_root);
        var stateService = new StateService(
            NullLogger<StateService>.Instance, pathResolver, encryption, steamAuthStorage);

        // The real service takes a dozen collaborators the sign-in never touches, so build it
        // uninitialized and fill in only what the sign-in path reads. This is how
        // SteamMappingConcurrencyTests reaches the same class.
        var service = (SteamKit2Service)RuntimeHelpers.GetUninitializedObject(serviceType ?? typeof(SteamKit2Service));
        SetPrivateField(service, "_logger", NullLogger.Instance);
        SetPrivateField(service, "_notifications",
            DispatchProxy.Create<ISignalRNotificationService, RecordingNotifications>());
        SetPrivateField(service, "_operationTracker", tracker);
        SetPrivateField(service, "_stateService", stateService);
        SetPrivateField(service, "_steamAuthRepository", steamAuthStorage);
        SetPrivateField(service, "_cancellationTokenSource", new CancellationTokenSource());
        SetPrivateField(service, "_sessionGate", sessionGate ?? new SemaphoreSlim(1, 1));
        SetPrivateField(service, "_loginOwnerLock", new object());
        SetPrivateField(service, "_depotToAppMappings", new ConcurrentDictionary<uint, HashSet<uint>>());
        return service;
    }

    internal static void SetPrivateField<T>(SteamKit2Service service, string name, T value)
    {
        for (var type = typeof(SteamKit2Service); type is not null; type = type.BaseType)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is not null)
            {
                field.SetValue(service, value);
                return;
            }
        }

        throw new InvalidOperationException($"Field '{name}' was not found.");
    }

    internal static async Task<int> FailConnectAttemptsAsync(SteamKit2Service service, Task work, bool timedOut)
    {
        int attempts = 0;
        TaskCompletionSource? lastSeen = null;
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!work.IsCompleted && DateTime.UtcNow < deadline)
        {
            TaskCompletionSource? current = GetPrivateField<TaskCompletionSource?>(service, "_connectedTcs");
            if (current is not null && !ReferenceEquals(current, lastSeen))
            {
                lastSeen = current;
                attempts++;
                Exception failure = timedOut
                    ? new TimeoutException("Connecting to Steam timed out")
                    : new SteamConnectionLostException("Disconnected from Steam");
                current.TrySetException(failure);
            }

            await Task.Delay(20);
        }

        return attempts;
    }

    internal static T GetPrivateField<T>(SteamKit2Service service, string name)
    {
        for (var type = typeof(SteamKit2Service); type is not null; type = type.BaseType)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is not null)
            {
                return (T)field.GetValue(service)!;
            }
        }

        throw new InvalidOperationException($"Field '{name}' was not found.");
    }
}
