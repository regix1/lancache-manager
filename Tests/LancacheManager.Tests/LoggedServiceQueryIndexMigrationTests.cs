using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Verifies that applying migrations from an empty database creates the case-insensitive
/// service lookup index on LogEntries without requiring an ICU collation.
/// </summary>
public sealed class LoggedServiceQueryIndexMigrationTests
{
    [Fact]
    public async Task MigratingFromEmptyDatabase_CreatesLogEntriesLowerServiceIndexAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var options = database.ScratchOptions();
        await using var context = new AppDbContext(options);
        try
        {
            await context.Database.MigrateAsync();

            var connectionString = context.Database.GetConnectionString()!;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT indexdef
                FROM pg_indexes
                WHERE tablename = 'LogEntries'
                  AND indexname = 'IX_LogEntries_LowerService'
                """,
                connection);
            var indexDef = (string?)await command.ExecuteScalarAsync();
            Assert.NotNull(indexDef);
            Assert.Contains("lower(", indexDef, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"Service\"", indexDef, StringComparison.Ordinal);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }
}
