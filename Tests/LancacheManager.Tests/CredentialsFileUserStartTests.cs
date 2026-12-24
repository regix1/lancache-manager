using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// When POSTGRES_USER is unset in external mode and both POSTGRES_HOST and POSTGRES_PASSWORD are
/// set, startup reads the username from postgres-credentials.json instead of signing in with the
/// default user.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class CredentialsFileUserStartTests
{
    [Fact]
    public async Task ExternalStartWithoutEnvUserReadsTheUsernameFromTheCredentialsFileAsync()
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        string connection = context.Database.GetConnectionString()!;
        await context.Database.MigrateAsync();

        var parsedConnection = new NpgsqlConnectionStringBuilder(connection);
        string role = "lm_creds_" + Guid.NewGuid().ToString("N")[..12];
        string password = parsedConnection.Password ?? string.Empty;
        string escapedPassword = password.Replace("'", "''", StringComparison.Ordinal);
        string root = Path.Combine(Path.GetTempPath(), $"lm-creds-user-{Guid.NewGuid():N}");
        string configDirectory = Path.Combine(root, "data", "config");
        string credentialsPath = Path.Combine(configDirectory, "postgres-credentials.json");
        bool roleCreated = false;

        try
        {
            await TestDatabase.ExecuteAsync(fixture.ConnectionString, $"CREATE ROLE {role} SUPERUSER LOGIN PASSWORD '{escapedPassword}'");
            roleCreated = true;

            Directory.CreateDirectory(configDirectory);
            string json = JsonSerializer.Serialize(new { username = role, password });
            await File.WriteAllTextAsync(credentialsPath, json);

            parsedConnection.Remove("Username");
            using var host = new EndpointAuthorizationHost(
                databaseConnection: parsedConnection.ConnectionString,
                temporaryRoot: root);
            IDbContextFactory<AppDbContext> contexts =
                host.Application.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using AppDbContext appContext = await contexts.CreateDbContextAsync();
            var used = new NpgsqlConnectionStringBuilder(appContext.Database.GetConnectionString()!);
            Assert.Equal(role, used.Username);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
            NpgsqlConnection.ClearAllPools();
            await HistoryImportSource.DropSourceAsync(connection);
            if (roleCreated)
            {
                await TestDatabase.ExecuteAsync(fixture.ConnectionString, $"DROP ROLE IF EXISTS {role}");
            }
        }
    }
}
