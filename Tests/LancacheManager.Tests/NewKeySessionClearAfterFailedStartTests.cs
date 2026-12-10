using LancacheManager.Infrastructure.Data;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A start that finds no API key file (the data folder was deleted) makes a new key, and the sessions signed in
/// under the old one must be cleared, so their browser cookies stop signing in. A start that writes the new key and
/// then stops on its database work leaves the key file behind, so the next start finds a key; it must still clear
/// those sessions.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class NewKeySessionClearAfterFailedStartTests
{
    [Fact]
    public async Task TheStartAfterOneThatStoppedPastTheNewKeyStillClearsTheOldSessionsAsync()
    {
        await using var fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        var connection = context.Database.GetConnectionString()!;
        var root = Path.Combine(Path.GetTempPath(), $"lm-new-key-sessions-{Guid.NewGuid():N}");
        try
        {
            await context.Database.MigrateAsync();
            // An installation with its administrator, and a session signed in before the data folder was deleted.
            var owner = AccountResetTests.Account(Guid.NewGuid(), primary: true);
            var earlier = AccountResetTests.Session(owner.Id, "active");
            context.UserAccounts.Add(owner);
            context.UserSessions.Add(earlier);
            await context.SaveChangesAsync();

            // The first start writes the new key, then its database work fails and the start stops.
            var databaseWorkReached = false;
            Assert.ThrowsAny<Exception>(() => new EndpointAuthorizationHost(
                databaseConnection: connection,
                temporaryRoot: root,
                keepTemporaryRoot: true,
                testServices: services => services.AddScoped<AccountResetService>(_ =>
                {
                    databaseWorkReached = true;
                    throw new InvalidOperationException("The database refused the startup work.");
                })));
            Assert.True(databaseWorkReached, "the first start stopped before its database work, so it never wrote the new key");

            // The next start runs on the same data folder, with the database answering.
            using (new EndpointAuthorizationHost(databaseConnection: connection, temporaryRoot: root))
            {
                context.ChangeTracker.Clear();
                Assert.False(
                    await context.UserSessions.AnyAsync(session => session.Id == earlier.Id),
                    "a session signed in before the new API key was made is still stored after the next start, so its "
                    + "browser cookie keeps signing in");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
            await HistoryImportSource.DropSourceAsync(connection);
        }
    }
}
