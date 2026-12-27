using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A sign-in step that fails takes the new session back out before it rethrows. When taking it back out fails too,
/// the step's own failure must still be seen: thrown to the caller, or written to the log. Both such steps run, the
/// guest-session end and the setup promotion, with the database refusing every call.
/// A first sign-in whose session cannot be saved leaves no account behind, and the next try signs the person in.
/// </summary>
// The installation behind the sign-ins touches the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ExternalSignInCleanupFailureTests
{
    private readonly Guid _administrator = Guid.NewGuid();

    [Fact]
    public async Task AFailedSignInStepIsStillSeenWhenTakingTheSessionBackOutFailsAsync()
    {
        var signIn = new ExternalSignInResult(Guid.NewGuid(), Guid.NewGuid(), "token", DateTime.UtcNow.AddHours(1), false);
        var guestEndFailure = new InvalidOperationException("ending the guest session failed");
        var promotionFailure = new InvalidOperationException("promoting the owner failed");
        // The guest-session end fails at its first database call; the promotion fails before any.
        var steps = new (string Name, Exception Original, Func<ExternalSignInService, Task> Run, bool FirstCallFails)[]
        {
            ("guest-session end", guestEndFailure,
                service => service.EndGuestSessionAsync(
                    new UserSession { Id = Guid.NewGuid(), SessionType = SessionType.Guest },
                    new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
                    signIn),
                true),
            ("setup promotion", promotionFailure,
                service => service.CompleteSetupAsync(signIn, () => throw promotionFailure),
                false)
        };
        var wrong = new List<string>();
        foreach (var (name, original, run, firstCallFails) in steps)
        {
            var database = new RefusingDatabase();
            if (firstCallFails) database.Refusals.Enqueue(original);
            database.Refusals.Enqueue(new InvalidOperationException("taking the session back out failed"));
            await using var services = new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(CapturingLogger<>))
                .AddSingleton((AccessService)RuntimeHelpers.GetUninitializedObject(typeof(AccessService)))
                .AddSingleton<IDbContextFactory<AppDbContext>>(database)
                .AddSingleton(new SessionService(database, null!, NullLogger<SessionService>.Instance, null!,
                    DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                    new ConfigurationBuilder().Build()))
                .AddSingleton(DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>())
                .BuildServiceProvider();
            var service = ActivatorUtilities.CreateInstance<ExternalSignInService>(services);

            Exception? thrown = null;
            try
            {
                await run(service);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            var logger = (CapturingLogger<ExternalSignInService>)services.GetRequiredService<ILogger<ExternalSignInService>>();
            var seen = Carries(thrown, original) || logger.Entries.Any(entry => Carries(entry.Exception, original));
            if (!seen)
                wrong.Add($"{name}: the caller got \"{thrown?.Message}\" and the log holds nothing of \"{original.Message}\"");
        }

        Assert.True(wrong.Count == 0,
            "a failed sign-in step was hidden by the failure of taking its session back out: " + string.Join("; ", wrong));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFirstSignInWhoseSessionIsNotSavedLeavesNoAccount_AndTheNextTrySignsInAsync(bool owner)
    {
        // The owner is known by identity alone, and one member is allowed.
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.OwnerIssuer = GitHubEvents.Issuer;
            login.OwnerSubject = "owner-subject";
            login.AllowedSubjects = ["member-subject"];
        });
        if (!owner)
            await SeedAdministratorAsync(installation);
        var fault = new SessionSaveFault();
        ExternalSignInService signIns = SignIns(installation, fault);
        var sent = (RecordingNotificationProxy)installation.App.GetRequiredService<ISignalRNotificationService>();

        Exception? thrown = await Record.ExceptionAsync(() => SignInAsync(installation, signIns, owner));

        Assert.Same(fault.Thrown, thrown);
        Assert.Empty(await SignedInAccountIdsAsync(installation));
        Assert.Single(sent.Sent(SignalREvents.AccountsChanged));

        ExternalSignInResult? signedIn = await SignInAsync(installation, signIns, owner);

        Assert.NotNull(signedIn);
        Assert.True(signedIn.AccountMissing);
        Assert.Equal(fault.AccountId, signedIn.AccountId);
        Assert.Equal(signedIn.AccountId, Assert.Single(await SignedInAccountIdsAsync(installation)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAccountThatExistedOrIsInUseStaysWhenASignInFailsAsync(bool existedBefore)
    {
        // The owner is known by identity alone, and one member is allowed.
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.OwnerIssuer = GitHubEvents.Issuer;
            login.OwnerSubject = "owner-subject";
            login.AllowedSubjects = ["member-subject"];
        });
        await SeedAdministratorAsync(installation);
        var fault = new SessionSaveFault();
        ExternalSignInService signIns = SignIns(installation, fault);
        if (existedBefore)
        {
            Assert.NotNull(await SignInAsync(installation, SignIns(installation), owner: false));
            await using AppDbContext context = installation.Database.Factory.CreateDbContext();
            await context.UserSessions.ExecuteUpdateAsync(set => set.SetProperty(session => session.IsRevoked, true));
        }
        else
        {
            // Another tab signs in on the new account just before this sign-in fails.
            fault.BeforeFault = async () => Assert.NotNull(await SignInAsync(installation, SignIns(installation), owner: false));
        }

        Exception? thrown = await Record.ExceptionAsync(() => SignInAsync(installation, signIns, owner: false));

        Assert.Same(fault.Thrown, thrown);
        Assert.Equal(fault.AccountId, Assert.Single(await SignedInAccountIdsAsync(installation)));
    }

    [Fact]
    public async Task CancelingBothFirstSignInsOfOnePersonLeavesNoAccountAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.OwnerIssuer = GitHubEvents.Issuer;
            login.OwnerSubject = "owner-subject";
            login.AllowedSubjects = ["member-subject"];
        });
        await SeedAdministratorAsync(installation);
        ExternalSignInService signIns = SignIns(installation);
        (ExternalSignInResult inserter, ExternalSignInResult concurrent) = await TwoFirstSignInsAsync(installation, signIns);

        await signIns.CancelAsync(inserter);
        Assert.Equal(inserter.AccountId, Assert.Single(await SignedInAccountIdsAsync(installation)));

        await signIns.CancelAsync(concurrent);
        Assert.Empty(await SignedInAccountIdsAsync(installation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelingOnlyOneFirstSignInOfOnePersonKeepsTheAccountAsync(bool cancelInserter)
    {
        await using SignInModeScene installation = await SignInModeScene.GitHubInstallationAsync(AccountMode.Oidc, login =>
        {
            login.OwnerIssuer = GitHubEvents.Issuer;
            login.OwnerSubject = "owner-subject";
            login.AllowedSubjects = ["member-subject"];
        });
        await SeedAdministratorAsync(installation);
        ExternalSignInService signIns = SignIns(installation);
        (ExternalSignInResult inserter, ExternalSignInResult concurrent) = await TwoFirstSignInsAsync(installation, signIns);

        await signIns.CancelAsync(cancelInserter ? inserter : concurrent);

        Assert.Equal(inserter.AccountId, Assert.Single(await SignedInAccountIdsAsync(installation)));
    }

    private static async Task<(ExternalSignInResult Inserter, ExternalSignInResult Concurrent)> TwoFirstSignInsAsync(
        SignInModeScene installation, ExternalSignInService signIns)
    {
        ExternalSignInResult? inserter = null;
        var interceptor = new InsertBeforeSave(async () =>
        {
            inserter = Assert.IsType<ExternalSignInResult>(await SignInAsync(installation, signIns, owner: false));
        });
        var contexts = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>(installation.Database.Options).AddInterceptors(interceptor).Options);
        ISignalRNotificationService notifications = installation.App.GetRequiredService<ISignalRNotificationService>();
        ExternalSignInService concurrentSignIns = SocialLoginTests.NewSignIns(
            installation.Access,
            contexts,
            new SessionService(contexts, installation.ApiKey, NullLogger<SessionService>.Instance, installation.State,
                notifications, installation.App.GetRequiredService<IConfiguration>()),
            notifications);

        ExternalSignInResult concurrent = Assert.IsType<ExternalSignInResult>(
            await SignInAsync(installation, concurrentSignIns, owner: false));
        Assert.NotNull(inserter);
        Assert.Equal(inserter.AccountId, concurrent.AccountId);
        return (inserter, concurrent);
    }

    /// <summary>A member gets an account only while there is a main administrator.</summary>
    private Task SeedAdministratorAsync(SignInModeScene installation)
        => installation.SeedAsync(SignInModeScene.Account(_administrator, "administrator", SessionType.Admin, mainAdmin: true));

    /// <summary>The accounts that a sign-in made: all of them but the seeded main administrator.</summary>
    private async Task<List<Guid>> SignedInAccountIdsAsync(SignInModeScene installation)
        => [.. (await installation.Access.AccountIdsAsync()).Where(id => id != _administrator)];

    private static ExternalSignInService SignIns(SignInModeScene installation, params SessionSaveFault[] faults)
    {
        var contexts = new TestDbContextFactory(
            new DbContextOptionsBuilder<AppDbContext>(installation.Database.Options).AddInterceptors(faults).Options);
        ISignalRNotificationService notifications = installation.App.GetRequiredService<ISignalRNotificationService>();
        return SocialLoginTests.NewSignIns(
            installation.Access,
            contexts,
            new SessionService(contexts, installation.ApiKey, NullLogger<SessionService>.Instance, installation.State,
                notifications, installation.App.GetRequiredService<IConfiguration>()),
            notifications);
    }

    /// <summary>The provider's callback: it asks whether the identity is allowed and then saves the sign-in.</summary>
    private static Task<ExternalSignInResult?> SignInAsync(SignInModeScene installation, ExternalSignInService signIns, bool owner)
    {
        string subject = owner ? "owner-subject" : "member-subject";
        OidcSettings login = Assert.IsType<OidcSettings>(installation.Access.GetLoginSettings("github", setup: false));
        Assert.True(installation.Access.IdentityAllowed("github", login.Revision, setup: false, ownerOnly: owner, GitHubEvents.Issuer, subject),
            "the login no longer lets this person in");
        return signIns.TryCreateSessionAsync(login, owner, GitHubEvents.Issuer, subject,
            new DefaultHttpContext { RequestServices = installation.App });
    }

    /// <summary>Refuses the first save of a new account session; every other write goes through.</summary>
    internal sealed class SessionSaveFault : SaveChangesInterceptor
    {
        public InvalidOperationException Thrown { get; } = new("the session could not be saved");

        public Guid? AccountId { get; private set; }

        public Func<Task>? BeforeFault { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            UserSession? added = saving.Context!.ChangeTracker.Entries<UserSession>()
                .FirstOrDefault(entry => entry.State == EntityState.Added)?.Entity;
            if (added is null || AccountId is not null)
            {
                return result;
            }

            AccountId = added.AccountId;
            if (BeforeFault is not null)
            {
                await BeforeFault();
            }
            throw Thrown;
        }
    }

    /// <summary>Whether <paramref name="error"/> is <paramref name="original"/> or holds it as a cause.</summary>
    private static bool Carries(Exception? error, Exception original) =>
        error is not null
        && (ReferenceEquals(error, original)
            || Carries(error.InnerException, original)
            || (error is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => Carries(inner, original))));

    /// <summary>A database that refuses every call, each with the next queued failure.</summary>
    private sealed class RefusingDatabase : IDbContextFactory<AppDbContext>
    {
        public Queue<Exception> Refusals { get; } = new();

        public AppDbContext CreateDbContext() =>
            throw (Refusals.Count > 0 ? Refusals.Dequeue() : new InvalidOperationException("the database is down"));

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    /// <summary>Runs the competing first insert right before this sign-in tries to insert the same new account.</summary>
    private sealed class InsertBeforeSave(Func<Task> beforeInsert) : SaveChangesInterceptor
    {
        private int _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData saving, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            bool addsAccount = saving.Context!.ChangeTracker.Entries<UserAccount>()
                .Any(entry => entry.State == EntityState.Added);
            if (addsAccount && Interlocked.Exchange(ref _ran, 1) == 0)
            {
                await beforeInsert();
            }

            return result;
        }
    }
}
