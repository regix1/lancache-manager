using System.Data.Common;
using System.Net;
using Docker.DotNet;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class AccountWipeDatabaseOutageTests
{
    private static readonly PrefillPlatform[] LoginPlatforms =
    [
        PrefillPlatform.Steam,
        PrefillPlatform.Epic,
        PrefillPlatform.Xbox
    ];

    [Fact]
    public async Task WipingAccounts_WhenCommitAnswerIsLostAndDatabaseStaysDown_KeepsMarksAndSignsOutOnceDatabaseAnswersAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        var lostCommit = new PrefillRunHistoryTests.LostCommitAnswer();
        int databaseRestored = 0;
        bool IsDatabaseDown() => lostCommit.Lost && Volatile.Read(ref databaseRestored) == 0;

        var connectionRefusal = new ConnectionRefusal(IsDatabaseDown);
        var commandGate = new CleanupCommandGate
        {
            NonQueryStarting = (_, _) =>
            {
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            },
            ReaderStarting = (_, _) =>
            {
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(installation.Database.ConnectionString)
            .AddInterceptors(lostCommit, connectionRefusal, commandGate)
            .Options;
        var interceptedContexts = new TestDbContextFactory(interceptedOptions);
        var interceptedAccess = new AccessService(
            installation.State,
            installation.App.GetRequiredService<IConfiguration>(),
            interceptedContexts);

        using PrefillContainerOrchestrationTests orchestration = new();
        using AccountWipeClearsGameLoginsTests.DaemonSet daemons =
            AccountWipeClearsGameLoginsTests.CreateSignedInDaemons(interceptedContexts, orchestration);
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        AccountsController controller = installation.Controller<AccountsController>(
            ownerSession,
            interceptedContexts,
            interceptedAccess);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => controller.WipeAccountsAsync());
        Assert.Contains("Connection lost", failure.ToString(), StringComparison.Ordinal);
        Assert.True(lostCommit.Lost);
        Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);

        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            Assert.Equal(0, daemons.LogoutCount(platform));
            Assert.True(daemons.IsLoginClearOwed(platform));
        }

        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            Assert.Equal(0, daemons.LogoutCount(platform));
            Assert.True(daemons.IsLoginClearOwed(platform));
        }

        Volatile.Write(ref databaseRestored, 1);
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            Assert.Equal(1, daemons.LogoutCount(platform));
            Assert.False(daemons.IsLoginClearOwed(platform));
        }
    }

    [Fact]
    public async Task WipingAccounts_WhenDeleteFailsAndDatabaseStaysDown_SignsNothingOutAndClearsMarksOnceDatabaseAnswersGuardAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        int outageStarted = 0;
        int databaseRestored = 0;
        bool IsDatabaseDown() => Volatile.Read(ref outageStarted) != 0 && Volatile.Read(ref databaseRestored) == 0;

        var connectionRefusal = new ConnectionRefusal(IsDatabaseDown);
        var commandGate = new CleanupCommandGate
        {
            NonQueryStarting = (command, _) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    Volatile.Write(ref outageStarted, 1);
                }
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            },
            ReaderStarting = (command, _) =>
            {
                if (command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                {
                    Volatile.Write(ref outageStarted, 1);
                }
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(installation.Database.ConnectionString)
            .AddInterceptors(connectionRefusal, commandGate)
            .Options;
        var interceptedContexts = new TestDbContextFactory(interceptedOptions);
        var interceptedAccess = new AccessService(
            installation.State,
            installation.App.GetRequiredService<IConfiguration>(),
            interceptedContexts);

        using PrefillContainerOrchestrationTests orchestration = new();
        using AccountWipeClearsGameLoginsTests.DaemonSet daemons =
            AccountWipeClearsGameLoginsTests.CreateSignedInDaemons(interceptedContexts, orchestration);
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }

        AccountsController controller = installation.Controller<AccountsController>(
            ownerSession,
            interceptedContexts,
            interceptedAccess);
        controller.ControllerContext.HttpContext.RequestServices = daemons.WrapServices(installation.App);

        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => controller.WipeAccountsAsync());
        Assert.Contains("Database unavailable", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref outageStarted));
        Assert.Equal(2, (await installation.LeftoverAccountsAsync()).Usernames.Count);

        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            Assert.Equal(0, daemons.LogoutCount(platform));
        }

        Volatile.Write(ref databaseRestored, 1);
        foreach (PrefillDaemonServiceBase daemon in daemons.AllDaemons)
        {
            await daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            Assert.Equal(0, daemons.LogoutCount(platform));
            Assert.False(daemons.IsLoginClearOwed(platform));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartAfterWipeInterruptedBeforeDeleteResult_FollowsStoredAccountsAsync(bool accountsDeleted)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        string stateRoot = Path.Combine(Path.GetTempPath(), $"account-wipe-restart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stateRoot);
        try
        {
            StateService firstState = StateTestMethods.CreateStateService(stateRoot);
            ScheduledPrefillConfigDto config = PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true);
            firstState.SetScheduledPrefillConfig(config);
            string installId = firstState.GetOrCreatePrefillInstallId();

            var wipeHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWipe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commandGate = new CleanupCommandGate
            {
                NonQueryStarting = async (command, cancellationToken) =>
                {
                    if (!accountsDeleted && command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                    {
                        wipeHeld.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await releaseWipe.Task.WaitAsync(cancellationToken);
                        throw OutageException();
                    }
                },
                ReaderStarting = async (command, cancellationToken) =>
                {
                    if (!accountsDeleted && command.CommandText.Contains("DELETE FROM \"UserAccounts\"", StringComparison.Ordinal))
                    {
                        wipeHeld.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await releaseWipe.Task.WaitAsync(cancellationToken);
                        throw OutageException();
                    }
                }
            };
            var holdCommit = new HoldAfterCommit(() => accountsDeleted, wipeHeld, releaseWipe, throwAfterRelease: true);
            DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(installation.Database.ConnectionString)
                .AddInterceptors(commandGate, holdCommit)
                .Options;
            var interceptedContexts = new TestDbContextFactory(interceptedOptions);
            var interceptedAccess = new AccessService(
                installation.State,
                installation.App.GetRequiredService<IConfiguration>(),
                interceptedContexts);

            using PrefillContainerOrchestrationTests orchestration = new();
            var sessions = new PrefillSessionService(installation.Database.Factory, NullLogger<PrefillSessionService>.Instance);
            var firstLookup = new DaemonLookup();
            var firstDaemons = new List<PrefillDaemonServiceBase>();
            var rigs = new List<RestartPlatformRig>();
            foreach (PrefillPlatform platform in LoginPlatforms)
            {
                string serviceName = platform.ToString().ToLowerInvariant();
                string containerName = $"{serviceName}-daemon-{installId}-persistent";
                string volumeName = $"lancache-prefill-persistent-{serviceName}-{installId}";
                firstState.SetPersistentPrefillVolume(platform, volumeName);
                string sessionId = await PrefillContainerOrchestrationTests.SeedActivePersistentRowAsync(
                    sessions, DateTime.UtcNow.AddDays(30), platform, containerName);
                string containerId = $"container-{sessionId}";
                var gateway = new RecordingContainerGateway();
                gateway.Volumes.Add(volumeName);
                gateway.AddContainer(new FakeContainer
                {
                    Id = containerId,
                    Name = containerName,
                    Running = true,
                    Labels =
                    {
                        ["lancache.prefill.persistent"] = "true",
                        ["lancache.prefill.service"] = platform.ToString(),
                        ["lancache.prefill.sessionId"] = sessionId,
                        ["lancache.prefill.userId"] = ScheduledPrefillConstants.DeriveSystemUserId().ToString(),
                        ["lancache.prefill.install"] = installId
                    },
                    Env = { "PREFILL_SOCKET_SECRET=deadbeefsecret", "PREFILL_USE_SOCKET=true" }
                });
                var firstClient = new FakeReconnectDaemonClient
                {
                    StatusHandler = _ => Task.FromResult<DaemonStatus?>(new DaemonStatus { Status = "logged-in" })
                };
                DaemonDeps firstDeps = orchestration.MakeDeps(interceptedContexts, sessions, config) with
                {
                    StateService = firstState
                };
                PrefillDaemonServiceBase firstDaemon = PrefillContainerOrchestrationTests.BuildDaemon(platform, firstDeps, gateway, firstClient);
                firstLookup.Daemons.Add(firstDaemon);
                firstDaemons.Add(firstDaemon);
                rigs.Add(new RestartPlatformRig(platform, gateway, containerId, volumeName));
            }

            try
            {
                foreach (PrefillDaemonServiceBase firstDaemon in firstDaemons)
                {
                    await firstDaemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }

                AccountsController controller = installation.Controller<AccountsController>(
                    ownerSession,
                    interceptedContexts,
                    interceptedAccess);
                controller.ControllerContext.HttpContext.RequestServices =
                    new AccountWipeClearsGameLoginsTests.WipeServices(installation.App, firstLookup.GetService);

                Task wipeTask = controller.WipeAccountsAsync();
                await wipeHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.All(LoginPlatforms, platform => Assert.True(firstState.IsPersistentLoginClearOwed(platform)));
                if (accountsDeleted)
                {
                    Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
                }
                else
                {
                    Assert.Equal(2, (await installation.LeftoverAccountsAsync()).Usernames.Count);
                }

                StateService secondState = StateTestMethods.CreateStateService(stateRoot);
                var secondDaemons = new List<(RestartPlatformRig Rig, PrefillDaemonServiceBase Daemon, FakeReconnectDaemonClient Client)>();
                try
                {
                    foreach (RestartPlatformRig rig in rigs)
                    {
                        bool loggedOut = false;
                        var secondClient = new FakeReconnectDaemonClient
                        {
                            StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                                new DaemonStatus { Status = loggedOut ? "not-logged-in" : "logged-in" }),
                            LogoutHandler = _ =>
                            {
                                loggedOut = true;
                                return Task.FromResult(true);
                            }
                        };
                        DaemonDeps secondDeps = orchestration.MakeDeps(installation.Database.Factory, sessions, config) with
                        {
                            StateService = secondState
                        };
                        PrefillDaemonServiceBase secondDaemon = PrefillContainerOrchestrationTests.BuildDaemon(
                            rig.Platform, secondDeps, rig.Gateway, secondClient);
                        secondDaemons.Add((rig, secondDaemon, secondClient));
                    }

                    foreach ((_, PrefillDaemonServiceBase secondDaemon, _) in secondDaemons)
                    {
                        await secondDaemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                    }

                    foreach ((RestartPlatformRig rig, PrefillDaemonServiceBase secondDaemon, FakeReconnectDaemonClient secondClient) in secondDaemons)
                    {
                        if (accountsDeleted)
                        {
                            Assert.True(IsCleared(secondDaemon, rig.Gateway, rig.ContainerId, rig.VolumeName, secondClient.LogoutCount, logoutsBefore: 0));
                        }
                        else
                        {
                            Assert.Equal(0, secondClient.LogoutCount);
                            Assert.Equal(DaemonAuthState.Authenticated, secondDaemon.GetActivePersistentSession()?.AuthState);
                            Assert.True(rig.Gateway.ContainsContainer(rig.ContainerId));
                            Assert.Contains(rig.VolumeName, rig.Gateway.Volumes);
                        }
                        Assert.False(secondState.IsPersistentLoginClearOwed(rig.Platform));
                    }
                }
                finally
                {
                    PrefillDaemonServiceBase.BeginStopBudget(firstDaemons);
                    releaseWipe.TrySetResult();
                    await Record.ExceptionAsync(() => wipeTask.WaitAsync(TimeSpan.FromSeconds(10)));
                    foreach ((_, PrefillDaemonServiceBase secondDaemon, _) in secondDaemons)
                    {
                        secondDaemon.Dispose();
                    }
                }
            }
            finally
            {
                foreach (PrefillDaemonServiceBase firstDaemon in firstDaemons)
                {
                    firstDaemon.Dispose();
                }
            }
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WipingAccountsWithLostCommitBesideFailingClearLogins_SignsOutOnceDatabaseAnswersAsync(bool wipeEndsFirst)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount member = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(owner, member);
        UserSession ownerSession = (await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;

        int outageStarted = 0;
        int databaseRestored = 0;
        int allowClear = 0;
        bool IsDatabaseDown() => Volatile.Read(ref outageStarted) != 0 && Volatile.Read(ref databaseRestored) == 0;

        var commitLanded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWipe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdCommit = new HoldAfterCommit(
            shouldHold: () =>
            {
                Volatile.Write(ref outageStarted, 1);
                return !wipeEndsFirst;
            },
            entered: commitLanded,
            release: releaseWipe,
            throwAfterRelease: false);
        var lostCommit = new PrefillRunHistoryTests.LostCommitAnswer();
        var connectionRefusal = new ConnectionRefusal(IsDatabaseDown);
        var commandGate = new CleanupCommandGate
        {
            NonQueryStarting = (_, _) =>
            {
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            },
            ReaderStarting = (_, _) =>
            {
                if (IsDatabaseDown())
                {
                    throw OutageException();
                }
                return Task.CompletedTask;
            }
        };

        DbContextOptions<AppDbContext> interceptedOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(installation.Database.ConnectionString)
            .AddInterceptors(holdCommit, lostCommit, connectionRefusal, commandGate)
            .Options;
        var interceptedContexts = new TestDbContextFactory(interceptedOptions);
        var interceptedAccess = new AccessService(
            installation.State,
            installation.App.GetRequiredService<IConfiguration>(),
            interceptedContexts);

        using PrefillContainerOrchestrationTests orchestration = new();
        var sessions = new PrefillSessionService(interceptedContexts, NullLogger<PrefillSessionService>.Instance);
        ScheduledPrefillConfigDto config = PrefillContainerOrchestrationTests.Config(PersistenceMode.FullPersistence, steamEnabled: true);
        var lookup = new DaemonLookup();
        var rigs = new List<ConcurrentPlatformRig>();
        var steamLogoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSteamLogout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        foreach (PrefillPlatform platform in LoginPlatforms)
        {
            PrefillPlatform currentPlatform = platform;
            string serviceName = platform.ToString().ToLowerInvariant();
            string containerId = $"{serviceName}-container";
            string volumeName = $"lancache-prefill-persistent-{serviceName}";
            var gateway = new RecordingContainerGateway();
            gateway.Volumes.Add(volumeName);
            gateway.AddContainer(new FakeContainer { Id = containerId, Name = containerId, Running = true });
            gateway.OnRemoveVolume = () => Volatile.Read(ref allowClear) == 0
                ? throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use")
                : Task.CompletedTask;
            gateway.FailNextRemoveContainer(new IOException("simulated remove failure"));
            int loggedOut = 0;
            var client = new FakeReconnectDaemonClient
            {
                StatusHandler = _ => Task.FromResult<DaemonStatus?>(
                    new DaemonStatus { Status = Volatile.Read(ref loggedOut) != 0 ? "not-logged-in" : "logged-in" }),
                LogoutHandler = async cancellationToken =>
                {
                    if (wipeEndsFirst && currentPlatform == PrefillPlatform.Steam && Volatile.Read(ref allowClear) == 0)
                    {
                        steamLogoutEntered.TrySetResult();
                        // TaskCompletionSource.Task takes no token
                        await releaseSteamLogout.Task.WaitAsync(cancellationToken);
                    }
                    if (Volatile.Read(ref allowClear) == 0)
                    {
                        return false;
                    }
                    Volatile.Write(ref loggedOut, 1);
                    return true;
                }
            };
            DaemonDeps deps = orchestration.MakeDeps(interceptedContexts, sessions, config);
            deps.StateService.SetPersistentPrefillVolume(platform, volumeName);
            PrefillDaemonServiceBase daemon = PrefillContainerOrchestrationTests.BuildDaemon(platform, deps, gateway, client);
            var session = new DaemonSession
            {
                Id = $"{serviceName}-{Guid.NewGuid():N}"[..16],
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
            lookup.Daemons.Add(daemon);
            rigs.Add(new ConcurrentPlatformRig(platform, daemon, gateway, client, deps.StateService, containerId, volumeName));
        }

        try
        {
            foreach (ConcurrentPlatformRig rig in rigs)
            {
                await rig.Daemon.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }

            IServiceProvider services = new AccountWipeClearsGameLoginsTests.WipeServices(installation.App, lookup.GetService);
            AccountsController controller = installation.Controller<AccountsController>(
                ownerSession,
                interceptedContexts,
                interceptedAccess);
            controller.ControllerContext.HttpContext.RequestServices = services;

            Task<List<ClearPersistentLoginServiceResultDto>> clearTask;
            Task wipeTask;
            if (wipeEndsFirst)
            {
                clearTask = PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None);
                await steamLogoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                wipeTask = controller.WipeAccountsAsync();
                Exception wipeFailure = await Assert.ThrowsAnyAsync<Exception>(() => wipeTask);
                Assert.Contains("Connection lost", wipeFailure.ToString(), StringComparison.Ordinal);

                releaseSteamLogout.TrySetResult();
                List<ClearPersistentLoginServiceResultDto> clearResults = await clearTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(3, clearResults.Count);
                Assert.All(clearResults, result => Assert.False(result.Success));
            }
            else
            {
                wipeTask = controller.WipeAccountsAsync();
                await commitLanded.Task.WaitAsync(TimeSpan.FromSeconds(10));

                clearTask = PrefillDaemonServiceBase.ClearAllPersistentLoginsAsync(services, CancellationToken.None);
                List<ClearPersistentLoginServiceResultDto> clearResults = await clearTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(3, clearResults.Count);
                Assert.All(clearResults, result => Assert.False(result.Success));

                releaseWipe.TrySetResult();
                Exception wipeFailure = await Assert.ThrowsAnyAsync<Exception>(() => wipeTask);
                Assert.Contains("Connection lost", wipeFailure.ToString(), StringComparison.Ordinal);
            }

            Assert.True(lostCommit.Lost);
            Assert.Empty((await installation.LeftoverAccountsAsync()).Usernames);
            Dictionary<PrefillPlatform, int> logoutsBeforeRecovery = rigs.ToDictionary(rig => rig.Platform, rig => rig.Client.LogoutCount);

            Volatile.Write(ref allowClear, 1);
            Volatile.Write(ref databaseRestored, 1);
            foreach (ConcurrentPlatformRig rig in rigs)
            {
                await rig.Daemon.ReconcilePersistentImageAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }

            foreach (ConcurrentPlatformRig rig in rigs)
            {
                Assert.True(IsCleared(rig.Daemon, rig.Gateway, rig.ContainerId, rig.VolumeName, rig.Client.LogoutCount, logoutsBeforeRecovery[rig.Platform]));
                Assert.False(rig.State.IsPersistentLoginClearOwed(rig.Platform));
            }
        }
        finally
        {
            releaseSteamLogout.TrySetResult();
            releaseWipe.TrySetResult();
            foreach (ConcurrentPlatformRig rig in rigs)
            {
                rig.Daemon.Dispose();
            }
        }
    }

    private static bool IsCleared(
        PrefillDaemonServiceBase daemon,
        RecordingContainerGateway gateway,
        string containerId,
        string volumeName,
        int logoutCount,
        int logoutsBefore)
    {
        if (!gateway.ContainsContainer(containerId))
        {
            return !gateway.Volumes.Contains(volumeName);
        }

        DaemonSession? session = daemon.GetActivePersistentSession();
        return logoutCount > logoutsBefore && session is { AuthState: not DaemonAuthState.Authenticated };
    }

    private static PostgresException OutageException()
        => new("Database unavailable", "ERROR", "ERROR", PostgresErrorCodes.ConnectionException);

    private sealed record RestartPlatformRig(
        PrefillPlatform Platform,
        RecordingContainerGateway Gateway,
        string ContainerId,
        string VolumeName);

    private sealed record ConcurrentPlatformRig(
        PrefillPlatform Platform,
        PrefillDaemonServiceBase Daemon,
        RecordingContainerGateway Gateway,
        FakeReconnectDaemonClient Client,
        IStateService State,
        string ContainerId,
        string VolumeName);

    private sealed class HoldAfterCommit(
        Func<bool> shouldHold,
        TaskCompletionSource entered,
        TaskCompletionSource release,
        bool throwAfterRelease) : DbTransactionInterceptor
    {
        private int _held;

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData evt,
            CancellationToken cancellationToken = default)
        {
            if (shouldHold() && Interlocked.Exchange(ref _held, 1) == 0)
            {
                entered.TrySetResult();
                // TaskCompletionSource.Task takes no token
                await release.Task.WaitAsync(cancellationToken);
                if (throwAfterRelease)
                {
                    throw OutageException();
                }
            }
        }
    }

    private sealed class ConnectionRefusal(Func<bool> isDown) : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData evt,
            InterceptionResult result)
        {
            if (isDown())
            {
                throw OutageException();
            }
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData evt,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (isDown())
            {
                throw OutageException();
            }
            return ValueTask.FromResult(result);
        }
    }
}
