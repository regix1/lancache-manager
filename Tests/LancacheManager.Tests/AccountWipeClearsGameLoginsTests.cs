using System.Net;
using Docker.DotNet;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// Deleting every account deletes what each account saved, its Steam, Epic and Xbox logins among it.
/// Those logins are files, not rows, so no database cascade removes them: left behind, the active login
/// an account owned keeps signing prefill in as a person who no longer has an account. Each way every
/// account is deleted is run: the switch to unauthenticated mode, the delete-every-account action, and a
/// start that finds <c>Security__SignInMode</c> forcing unauthenticated mode.
/// </summary>
// Ending every session touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountWipeClearsGameLoginsTests
{
    [Theory]
    [InlineData("the switch to unauthenticated mode")]
    [InlineData("the delete-every-account action")]
    [InlineData("a start with Security__SignInMode forcing unauthenticated mode")]
    public async Task DeletingEveryAccount_LeavesNoSavedOrActiveGameLoginOfADeletedAccountAsync(string deletion)
    {
        var atStart = deletion.StartsWith("a start", StringComparison.Ordinal);
        await using var installation = await SignInModeScene.CreateAsync(
            new Dictionary<string, string?>(),
            access =>
            {
                access.Mode = AccountMode.ApiKeyPassword;
                access.SetupVersion = AccessSettings.RequiredSetupVersion;
            });
        var logins = installation.Logins;
        var ownerId = logins.Owner.AccountId!.Value;
        var memberId = logins.Other.AccountId!.Value;
        var owner = SignInModeScene.Account(ownerId, "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner, SignInModeScene.Account(memberId, "member", SessionType.User, mainAdmin: false));
        var (_, ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner);

        // The owner signed Steam and Xbox in, the member signed Epic in.
        logins.Seed();
        logins.Epic.SaveAuthData(new EpicAuthData { OwnerAccountId = memberId, RefreshToken = "epic", AccountId = "epic-account" });
        logins.Xbox.SaveAuthData(new XboxAuthData { OwnerAccountId = ownerId, RefreshToken = "xbox", DeviceKeyPkcs8 = "device-key" });
        var deleted = new[] { ownerId, memberId };
        var directories = new (string Service, string Directory)[]
        {
            ("Steam", logins.Storage.GetAuthDirectory()),
            ("Epic", logins.Epic.GetAuthDirectory()),
            ("Xbox", logins.Xbox.GetAuthDirectory())
        };
        string SavedPath(string directory, Guid account) => Path.Combine(directory, "saved", $"{account:N}.json");
        Assert.True(File.Exists(SavedPath(directories[0].Directory, ownerId)), "the owner's Steam login was not saved, so the test proves nothing");

        if (deletion.StartsWith("the switch", StringComparison.Ordinal))
        {
            var saved = await installation.Controller<AccessController>(ownerSession).SetUpAsync(
                UnauthenticatedModeWipesAccountsTests.ConfirmingAccountWipe(new AccessSetupRequest
                {
                    Mode = AccountMode.Unauthenticated,
                    AcknowledgeUnauthenticated = true,
                    ApiKey = installation.ApiKey.GetApiKey()
                }, accountCount: 2));
            Assert.True(saved.Result is OkObjectResult, $"the confirmed switch was answered {(saved.Result as ObjectResult)?.StatusCode}");
        }
        else if (!atStart)
        {
            var wiped = await installation.Controller<AccountsController>(ownerSession).WipeAccountsAsync();
            Assert.True(wiped.Result is OkObjectResult, $"the delete-every-account action was answered {(wiped.Result as ObjectResult)?.StatusCode}");
        }

        await using var restarted = atStart
            ? installation.Restart(new Dictionary<string, string?> { ["Security:SignInMode"] = "unauthenticated" })
            : null;
        if (restarted is not null)
            await restarted.StartAsync();

        await using (var read = await installation.Database.Factory.CreateDbContextAsync())
            Assert.True(!read.UserAccounts.Any(), $"{deletion} left accounts in place, so it never reached the logins");

        var wrong = new List<string>();
        foreach (var (service, directory) in directories)
            foreach (var account in deleted.Where(account => File.Exists(SavedPath(directory, account))))
                wrong.Add($"the saved {service} login of deleted account {(account == ownerId ? "owner" : "member")} is still on disk");
        var steam = logins.Storage.GetAuthData();
        if (steam.OwnerAccountId is { } steamOwner && deleted.Contains(steamOwner) && steam.RefreshToken is not null)
            wrong.Add("the active Steam login still signs prefill in as the deleted owner");
        var epic = logins.Epic.GetAuthData();
        if (epic.OwnerAccountId is { } epicOwner && deleted.Contains(epicOwner) && epic.RefreshToken is not null)
            wrong.Add("the active Epic login still signs prefill in as the deleted member");
        var xbox = logins.Xbox.GetAuthData();
        if (xbox.OwnerAccountId is { } xboxOwner && deleted.Contains(xboxOwner) && xbox.RefreshToken is not null)
            wrong.Add("the active Xbox login still signs prefill in as the deleted owner");
        Assert.True(wrong.Count == 0, $"after {deletion} deleted every account: " + string.Join("; ", wrong));
    }

    [Fact]
    public async Task WipingAccounts_ClearsSignedInAlwaysOnContainersAfterDeletingAccountsAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        bool[]? marksAtSteamLogout = null;
        bool[]? marksAtEpicLogout = null;
        DaemonSet? daemons = null;
        daemons = CreateSignedInDaemons(
            installation.Database.Factory,
            orchestration,
            onLogout: platform =>
            {
                if (platform == PrefillPlatform.Steam)
                {
                    marksAtSteamLogout =
                    [
                        daemons!.IsLoginClearOwed(PrefillPlatform.Steam),
                        daemons.IsLoginClearOwed(PrefillPlatform.Epic),
                        daemons.IsLoginClearOwed(PrefillPlatform.Xbox)
                    ];
                }
                else if (platform == PrefillPlatform.Epic)
                {
                    marksAtEpicLogout =
                    [
                        daemons!.IsLoginClearOwed(PrefillPlatform.Steam),
                        daemons.IsLoginClearOwed(PrefillPlatform.Epic),
                        daemons.IsLoginClearOwed(PrefillPlatform.Xbox)
                    ];
                }
            });
        using DaemonSet ownedDaemons = daemons;

        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        ActionResult<MessageResponse> result = await controller.WipeAccountsAsync();
        AccountWipeResponse response = Assert.IsType<AccountWipeResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Empty(response.FailedLoginServices);
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.NotNull(marksAtSteamLogout);
        Assert.NotNull(marksAtEpicLogout);
        Assert.Equal([true, true, true], marksAtSteamLogout!);
        Assert.Equal([false, true, true], marksAtEpicLogout!);
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Epic));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Xbox));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Epic));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Xbox));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WipingAccounts_WhenAccountDeleteThrows_ClearsNoContainerAsync(bool stopping)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        using DaemonSet daemons = CreateSignedInDaemons(installation.Database.Factory, orchestration);
        if (stopping)
        {
            PrefillDaemonServiceBase.BeginStopBudget(daemons.AllDaemons);
        }

        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        await TestDatabase.RefuseDeletesAsync(installation.Database.Factory, "UserAccounts");
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => controller.WipeAccountsAsync());
        }
        finally
        {
            await using AppDbContext context = await installation.Database.Factory.CreateDbContextAsync();
            await context.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER IF EXISTS refuse_row_delete ON "UserAccounts";
                DROP FUNCTION IF EXISTS refuse_row_delete();
                """);
        }

        Assert.Equal(2, (await installation.LeftoverAccountsAsync()).Usernames.Count);
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Epic));
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Xbox));
        Assert.Equal(0, daemons.DestructiveCallCount);
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Epic));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Xbox));
    }

    [Fact]
    public async Task WipingAccounts_WhenLastPushThrows_SignsContainersOutClearsMarksAndThrowsAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        using DaemonSet daemons = CreateSignedInDaemons(installation.Database.Factory, orchestration);
        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = new WipeServices(
            daemons.WrapServices(installation.App),
            serviceType => serviceType == typeof(ISignalRNotificationService)
                ? throw new InvalidOperationException("simulated push failure")
                : null);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.WipeAccountsAsync());

        Assert.Equal("simulated push failure", failure.Message);
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Epic));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Xbox));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Steam));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Epic));
        Assert.False(daemons.IsLoginClearOwed(PrefillPlatform.Xbox));
    }

    [Fact]
    public async Task WipingAccounts_WhenOneServiceClearFails_DeletesAccountsAndNamesOnlyThatServiceAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        using DaemonSet daemons = CreateSignedInDaemons(
            installation.Database.Factory,
            orchestration,
            epicLogout: _ => Task.FromResult(false));
        daemons.Gateway(PrefillPlatform.Epic).FailNextRemoveContainer(new IOException("simulated remove failure"));
        daemons.Gateway(PrefillPlatform.Epic).FailNextRemoveVolume(new DockerApiException(HttpStatusCode.Conflict, "volume in use"));

        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        ActionResult<MessageResponse> result = await controller.WipeAccountsAsync();
        AccountWipeResponse response = Assert.IsType<AccountWipeResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.Equal([PrefillPlatform.Epic], response.FailedLoginServices);
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Xbox));
    }

    [Fact]
    public async Task WipingAccounts_WhenClearThrows_DeletesAccountsAndNamesAllServicesAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = new WipeServices(
            installation.App,
            serviceType => serviceType == typeof(SteamDaemonService)
                ? throw new InvalidOperationException("simulated service resolution failure")
                : null);

        ActionResult<MessageResponse> result = await controller.WipeAccountsAsync();
        AccountWipeResponse response = Assert.IsType<AccountWipeResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.Equal([PrefillPlatform.Steam, PrefillPlatform.Epic, PrefillPlatform.Xbox], response.FailedLoginServices);
    }

    [Fact]
    public async Task WipingAccounts_WhenClearNeverEndsAfterOneService_DeletesAccountsAndNamesRemainingServicesAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        using DaemonSet daemons = CreateSignedInDaemons(
            installation.Database.Factory,
            orchestration,
            epicLogout: async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return true;
            });

        AccountsController controller = installation.Controller<AccountsController>(ownerSession);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        ActionResult<MessageResponse> result = await controller.WipeAccountsAsync();
        AccountWipeResponse response = Assert.IsType<AccountWipeResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
        Assert.Equal([PrefillPlatform.Epic, PrefillPlatform.Xbox], response.FailedLoginServices);
        Assert.Equal(1, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Xbox));
    }

    [Fact]
    public async Task DeletingOneAccountAndSwitchingSignInOff_ClearNoAlwaysOnContainerAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        using PrefillContainerOrchestrationTests orchestration = new();
        using DaemonSet daemons = CreateSignedInDaemons(installation.Database.Factory, orchestration);
        IServiceProvider services = daemons.WrapServices(installation.App);

        AccountsController accountsController = installation.Controller<AccountsController>(ownerSession);
        accountsController.ControllerContext.HttpContext.RequestServices = services;
        ActionResult<MessageResponse> deleted = await accountsController.DeleteAccountAsync(member.Id);
        Assert.IsType<OkObjectResult>(deleted.Result);

        AccessController accessController = installation.Controller<AccessController>(ownerSession);
        accessController.ControllerContext.HttpContext.RequestServices = services;
        ActionResult<AccessSetupResponse> switched = await accessController.SetUpAsync(installation.UnauthenticatedSwitchRequest(1));
        Assert.IsType<OkObjectResult>(switched.Result);

        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Steam));
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Epic));
        Assert.Equal(0, daemons.LogoutCount(PrefillPlatform.Xbox));
        Assert.Equal(0, daemons.DestructiveCallCount);
    }

    internal static DaemonSet CreateSignedInDaemons(
        IDbContextFactory<AppDbContext> database,
        PrefillContainerOrchestrationTests orchestration,
        Func<CancellationToken, Task<bool>>? epicLogout = null,
        Action<PrefillPlatform>? onLogout = null,
        bool dockerAvailable = true)
    {
        var sessionService = new PrefillSessionService(database, Microsoft.Extensions.Logging.Abstractions.NullLogger<PrefillSessionService>.Instance);
        ScheduledPrefillConfigDto config = PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true);
        var entries = new Dictionary<PrefillPlatform, (PrefillDaemonServiceBase Daemon, RecordingContainerGateway Gateway, FakeReconnectDaemonClient Client, IStateService State)>();

        foreach (PrefillPlatform platform in new[] { PrefillPlatform.Steam, PrefillPlatform.Epic, PrefillPlatform.Xbox })
        {
            var gateway = new RecordingContainerGateway(available: dockerAvailable)
            {
                HoldGetVersion = !dockerAvailable
            };
            PrefillPlatform currentPlatform = platform;
            var client = new FakeReconnectDaemonClient
            {
                StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "not-logged-in" }),
                LogoutHandler = platform == PrefillPlatform.Epic && epicLogout is not null
                    ? async cancellationToken =>
                    {
                        onLogout?.Invoke(currentPlatform);
                        return await epicLogout(cancellationToken);
                    }
                    : _ =>
                    {
                        onLogout?.Invoke(currentPlatform);
                        return Task.FromResult(true);
                    }
            };
            DaemonDeps deps = orchestration.MakeDeps(database, sessionService, config);
            PrefillDaemonServiceBase daemon = PrefillContainerOrchestrationTests.BuildDaemon(
                platform,
                deps,
                gateway,
                client);
            string containerId = $"{platform.ToString().ToLowerInvariant()}-container";
            gateway.AddContainer(new FakeContainer { Id = containerId, Name = containerId, Running = true });
            var session = new DaemonSession
            {
                Id = $"{platform.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}"[..16],
                UserId = ScheduledPrefillConstants.DeriveSystemUserId(),
                Status = DaemonSessionStatus.Active,
                IsPersistent = true,
                AuthState = DaemonAuthState.Authenticated,
                ContainerId = containerId,
                ContainerName = containerId,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                Client = client
            };
            PrefillContainerOrchestrationTests.SessionsOf(daemon)[session.Id] = session;
            entries[platform] = (daemon, gateway, client, deps.StateService);
        }

        return new DaemonSet(entries);
    }

    internal sealed class DaemonSet : IDisposable
    {
        private readonly Dictionary<PrefillPlatform, (PrefillDaemonServiceBase Daemon, RecordingContainerGateway Gateway, FakeReconnectDaemonClient Client, IStateService State)> _entries;

        public DaemonSet(Dictionary<PrefillPlatform, (PrefillDaemonServiceBase Daemon, RecordingContainerGateway Gateway, FakeReconnectDaemonClient Client, IStateService State)> entries)
            => _entries = entries;

        public IEnumerable<PrefillDaemonServiceBase> AllDaemons => _entries.Values.Select(entry => entry.Daemon);
        public int LogoutCount(PrefillPlatform platform) => _entries[platform].Client.LogoutCount;
        public bool IsLoginClearOwed(PrefillPlatform platform) => _entries[platform].State.IsPersistentLoginClearOwed(platform);
        public RecordingContainerGateway Gateway(PrefillPlatform platform) => _entries[platform].Gateway;
        public int DestructiveCallCount => _entries.Values.Sum(entry => entry.Gateway.DestructiveCallCount);

        public WipeServices WrapServices(IServiceProvider inner)
        {
            var lookup = new DaemonLookup();
            lookup.Daemons.AddRange(_entries.Values.Select(entry => entry.Daemon));
            return new WipeServices(inner, lookup.GetService);
        }

        public void Dispose()
        {
            foreach ((PrefillDaemonServiceBase daemon, _, _, _) in _entries.Values)
            {
                daemon.Dispose();
            }
        }
    }

    internal sealed class WipeServices : IServiceProvider
    {
        private readonly IServiceProvider _inner;
        private readonly Func<Type, object?> _override;

        public WipeServices(IServiceProvider inner, Func<Type, object?> serviceOverride)
        {
            _inner = inner;
            _override = serviceOverride;
        }

        public object? GetService(Type serviceType)
            => _override(serviceType) ?? _inner.GetService(serviceType);
    }
}
