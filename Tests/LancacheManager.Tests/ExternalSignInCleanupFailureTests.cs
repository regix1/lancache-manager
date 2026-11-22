using System.Reflection;
using System.Runtime.CompilerServices;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A sign-in step that fails takes the new session back out before it rethrows. When taking it back out fails too,
/// the step's own failure must still be seen: thrown to the caller, or written to the log. Both such steps run, the
/// guest-session end and the setup promotion, with the database refusing every call.
/// </summary>
public sealed class ExternalSignInCleanupFailureTests
{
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
}
