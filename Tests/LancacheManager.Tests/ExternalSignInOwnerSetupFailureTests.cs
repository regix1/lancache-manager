using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A first owner setup through an external sign-in service that fails after saving the owner row
/// must remove the unused owner account (and any uncookied session) so the next setup try works.
/// </summary>
// SessionService touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInOwnerSetupFailureTests
{
    [Theory]
    [InlineData("owner-link")]
    [InlineData("after-session")]
    public async Task FailedFirstOwnerSetupRemovesAccountAndAllowsRetryAsync(string failurePoint)
    {
        string root = Path.Combine(Path.GetTempPath(), $"lcm-owner-setup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using TestDatabase database = await TestDatabase.CreateAsync();
            (IPathResolver resolver, SecureStateEncryptionService encryption, SteamAuthStorageService steamAuth) =
                OperationRepairTests.StateParts(root);
            var state = new ScheduledPrefillServiceTests.TestStateService(
                NullLogger<StateService>.Instance,
                resolver,
                encryption,
                steamAuth);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Security:ApiKeyPath"] = Path.Combine(root, "api-key.txt")
                })
                .Build();
            ISignalRNotificationService notifications =
                DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
            var access = new AccessService(state, configuration, database.Factory);
            access.Apply(ExternalSignInDatabaseOutageTests.SetupRequest(LoginKind.GitHub, "github-client"), null);

            string loginId = AccessService.LoginId(LoginKind.GitHub);
            OidcSettings pending = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));

            bool armAfterSessionInsert = false;
            bool shouldFailNextAccountRead = false;
            var readFault = new CleanupCommandGate
            {
                ReaderStarting = (command, _) =>
                {
                    if (shouldFailNextAccountRead && command.CommandText.Contains("\"UserAccounts\"", StringComparison.Ordinal))
                    {
                        shouldFailNextAccountRead = false;
                        throw new InvalidOperationException("Injected account read failure after session creation.");
                    }
                    return Task.CompletedTask;
                }
            };
            var sessionSave = new SessionInsertedObserver(() =>
            {
                if (armAfterSessionInsert)
                {
                    shouldFailNextAccountRead = true;
                }
            });
            var contexts = new TestDbContextFactory(
                new DbContextOptionsBuilder<AppDbContext>(database.Options)
                    .AddInterceptors(sessionSave, readFault)
                    .Options);
            var sessions = new SessionService(
                contexts,
                new ApiKeyService(NullLogger<ApiKeyService>.Instance, configuration, resolver),
                NullLogger<SessionService>.Instance,
                state,
                notifications,
                configuration);
            ExternalSignInService signIns = SocialLoginTests.NewSignIns(access, contexts, sessions, notifications);
            await using ServiceProvider app = new ServiceCollection().BuildServiceProvider();

            if (failurePoint == "owner-link")
            {
                state.FailWrites = true;
            }
            else
            {
                armAfterSessionInsert = true;
            }

            Exception? thrown = await Record.ExceptionAsync(() => signIns.TryCreateSessionAsync(
                pending,
                owner: true,
                GitHubEvents.Issuer,
                "first-owner",
                new DefaultHttpContext { RequestServices = app },
                setupStartedWithSignInOff: true,
                setup: true));

            Assert.NotNull(thrown);

            state.FailWrites = false;
            armAfterSessionInsert = false;
            shouldFailNextAccountRead = false;

            await using (var verify = new AppDbContext(database.Options))
            {
                Assert.Empty(await verify.UserAccounts.ToListAsync());
                Assert.Empty(await verify.UserSessions.Where(session => !session.IsRevoked).ToListAsync());
            }

            OidcSettings retrySettings = Assert.IsType<OidcSettings>(access.GetLoginSettings(loginId, setup: true));
            ExternalSignInResult? retried = await signIns.TryCreateSessionAsync(
                retrySettings,
                owner: true,
                GitHubEvents.Issuer,
                "first-owner",
                new DefaultHttpContext { RequestServices = app },
                setupStartedWithSignInOff: true,
                setup: true);

            Assert.NotNull(retried);
            Assert.True(retried.AccountMissing);
            await using (var verify = new AppDbContext(database.Options))
            {
                UserAccount owner = Assert.Single(await verify.UserAccounts.ToListAsync());
                Assert.True(owner.IsMainAdmin);
                Assert.Equal(retried.AccountId, owner.Id);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class SessionInsertedObserver(Action onSessionSaved) : SaveChangesInterceptor
    {
        private bool _sessionPending;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _sessionPending = saving.Context!.ChangeTracker.Entries<UserSession>()
                .Any(entry => entry.State == EntityState.Added);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData saved,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (_sessionPending)
            {
                _sessionPending = false;
                onSessionSaved();
            }
            return ValueTask.FromResult(result);
        }
    }
}
