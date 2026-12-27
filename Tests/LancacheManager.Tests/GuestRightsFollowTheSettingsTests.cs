using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// An admin turns "guests may prefill" on for two services in one save, and the save breaks at one of its database
/// steps. Whatever the step, no guest then holds a right for a service whose switch is off. A switch may stay on
/// without the rights. A save that nothing breaks gives every signed-in guest both rights at once.
/// </summary>
// Building the scene resets the process-wide shared session (SessionService._authDisabledAdminSession).
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class GuestRightsFollowTheSettingsTests
{
    private const string Commit = "COMMIT";

    private static readonly PrefillPlatform[] _services = [PrefillPlatform.Steam, PrefillPlatform.BattleNet];

    public enum Break
    {
        /// <summary>The database does the step, its answer is lost, and it answers again after one more try.</summary>
        AnswerLost,
        /// <summary>The database does the step, its answer is lost, and it stays away.</summary>
        AnswerLostAndDatabaseAway,
        /// <summary>The database is away from before the step.</summary>
        DatabaseAway,
        /// <summary>The app ends after the step, so it writes nothing more, neither rows nor its settings file.</summary>
        AppEnds
    }

    [Theory]
    [InlineData(Break.AnswerLost)]
    [InlineData(Break.AnswerLostAndDatabaseAway)]
    [InlineData(Break.DatabaseAway)]
    [InlineData(Break.AppEnds)]
    public async Task NoGuestHoldsARightWhoseSwitchIsOffAsync(Break kind)
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);

        var wrong = new List<string>();
        int step = 0;
        while (await SaveBrokenAtAsync(scene, owner, kind, ++step, wrong, unfinished: []) is not null)
            Assert.True(step < 100, "the save never came to its end");

        Assert.True(step > 1, "the save asked nothing of the database, so the case proves nothing");
        Assert.True(wrong.Count == 0, $"{kind}: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// The database stores the commit, only its answer is lost, and the database is back after one more try. The save is
    /// then done: both guests hold both rights, both switches are on, and the admin is told so.
    /// </summary>
    [Fact]
    public async Task ASaveWhoseCommitLosesOnlyItsAnswerIsDoneAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        UserSession owner = await SignInWhileItsAccountIsDeletedTests.OwnerSessionAsync(scene);

        var unfinished = new List<string>();
        int step = 0, commits = 0;
        while (await SaveBrokenAtAsync(scene, owner, Break.AnswerLost, ++step, wrong: [], unfinished) is { } brokenStep)
        {
            Assert.True(step < 100, "the save never came to its end");
            if (brokenStep == Commit)
                commits++;
        }

        Assert.True(commits > 0, "the save committed nothing, so the case proves nothing");
        Assert.True(unfinished.Count == 0, $"the commit was stored, but {string.Join("; ", unfinished)}");
    }

    /// <summary>
    /// Saves once and adds to <paramref name="wrong"/> what is wrong afterwards, and to <paramref name="unfinished"/>
    /// what a save that broke at its commit left undone. Returns the step that broke, or null when the save has no such
    /// step, so nothing broke it.
    /// </summary>
    private static async Task<string?> SaveBrokenAtAsync(
        SignInModeScene scene, UserSession owner, Break kind, int step, List<string> wrong, List<string> unfinished)
    {
        using var install = new GuestPrefillConfigOrderTests();
        OperationRepairTests.FailingStateService state = install._stateService;
        state.SetGuestPrefillEnabledByDefault(false);
        state.SetBattleNetGuestPrefillEnabledByDefault(false);
        // Two rows, so each save of the rights is a transaction with a commit.
        UserSession[] guests = [GuestRateLockRaceTests.Guest(Guid.NewGuid()), GuestRateLockRaceTests.Guest(Guid.NewGuid())];
        await EventWindowLinkTests.SeedAsync(scene.Database, [.. guests]);

        var broken = new BrokenConnection(kind, step, () => state.FailStateWrites = true);
        // The retries of the shipped connection (EnableRetryOnFailure in Program.cs), but only one and at once.
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(scene.Database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), null))
            .AddInterceptors(broken, broken.Commands)
            .Options);
        SessionService sessions = ActivatorUtilities.CreateInstance<SessionService>(scene.App, contexts, state);
        AuthController controller = scene.Controller<AuthController>(owner, contexts, sessions, state);
        controller.HttpContext.RequestServices = new DaemonLookup();

        ActionResult<SetGuestPrefillConfigResponse>? answer = null;
        Exception? failure = await Record.ExceptionAsync(async () => answer = await controller.SetGuestPrefillConfigAsync(
            new GuestPrefillConfigRequest
            {
                EnabledByDefault = true,
                DurationHours = 3,
                BattleNetEnabledByDefault = true,
                BattleNetDurationHours = 3
            }));

        await using AppDbContext read = await scene.Database.Factory.CreateDbContextAsync();
        List<UserSession> stored = await read.UserSessions.AsNoTracking()
            .Where(session => session.SessionType == SessionType.Guest).ToListAsync();
        await read.UserSessions.Where(session => session.SessionType == SessionType.Guest).ExecuteDeleteAsync();
        foreach (PrefillPlatform service in _services)
        {
            int withTheRight = stored.Count(guest => SessionService.GetPrefillExpiresAt(guest, service) > DateTime.UtcNow);
            bool on = install.StoredDefault(service).Enabled;
            string answered = failure is null ? "answered" : $"failed with {failure.GetType().Name}";
            bool done = withTheRight == guests.Length && on && answer?.Result is OkObjectResult;
            if (withTheRight > 0 && !on)
                wrong.Add($"broken at step {step} ({broken.StepName}), the save {answered}, the {service} switch is off, and {withTheRight} guests may prefill");
            if (!broken.Happened && !done)
                wrong.Add($"nothing broke the save, it {answered}, and {withTheRight} of {guests.Length} guests have the {service} right");
            if (broken.StepName == Commit && !done)
                unfinished.Add($"broken at step {step}, the save {answered}, the {service} switch is {(on ? "on" : "off")}, and {withTheRight} of {guests.Length} guests have the right");
        }
        return broken.Happened ? broken.StepName : null;
    }

    /// <summary>The error of a lost connection, which the shipped retries take up.</summary>
    internal static NpgsqlException Lost() => new("The connection was lost", new IOException("Injected connection loss"));

    /// <summary>
    /// Breaks the connection at one of the save's steps. A step is a command or a commit, counted from 1. The error is
    /// the one of a lost connection, which the shipped retries take up.
    /// </summary>
    private sealed class BrokenConnection : DbTransactionInterceptor
    {
        private readonly Break _kind;
        private readonly int _breakAt;
        private readonly Action _appEnds;
        private int _step;
        private int _refusals;

        public BrokenConnection(Break kind, int breakAt, Action appEnds)
        {
            _kind = kind;
            _breakAt = breakAt;
            _appEnds = appEnds;
            _refusals = kind == Break.AnswerLost ? 1 : int.MaxValue;
            Commands = new CleanupCommandGate
            {
                ReaderStarting = (command, _) => StartingAsync(command.CommandText),
                ReaderFinished = (_, _) => FinishedAsync(),
                NonQueryStarting = (command, _) => StartingAsync(command.CommandText),
                NonQueryFinished = (_, _) => FinishedAsync()
            };
        }

        public CleanupCommandGate Commands { get; }

        public bool Happened { get; private set; }

        /// <summary>The step that broke.</summary>
        public string StepName { get; private set; } = "none";

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData commit, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await StartingAsync(Commit);
            return result;
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData commit, CancellationToken cancellationToken = default)
            => FinishedAsync();

        private Task StartingAsync(string step)
        {
            if (Happened)
                return _refusals-- > 0 ? throw Lost() : Task.CompletedTask;
            if (++_step != _breakAt)
                return Task.CompletedTask;
            StepName = step.Split(' ', '\r', '\n')[0];
            if (_kind != Break.DatabaseAway)
                return Task.CompletedTask;
            Happened = true;
            throw Lost();
        }

        private Task FinishedAsync()
        {
            if (Happened || _step != _breakAt)
                return Task.CompletedTask;
            Happened = true;
            if (_kind != Break.AppEnds)
                throw Lost();
            _appEnds();
            return Task.CompletedTask;
        }
    }
}
