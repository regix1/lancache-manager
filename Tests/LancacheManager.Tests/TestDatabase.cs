using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// A throwaway copy of the application's tables on the local PostgreSQL server, dropped again on
/// disposal. Every instance gets a schema of its own inside one shared database: xUnit runs test
/// classes in parallel, so two instances alive at once must not see each other's rows, and a schema
/// is the cheapest thing PostgreSQL will create and drop concurrently. A database each serializes on
/// the template PostgreSQL copies from, and one transaction rolled back at the end cannot hold tests
/// that deliberately write from a second connection.
/// </summary>
internal sealed class TestDatabase : IAsyncDisposable
{
    /// <summary>
    /// The server the schemas live on. CI starts a postgres service with these credentials and a
    /// local checkout is expected to have one running with them too. The address is written out
    /// rather than "localhost": that name resolves to ::1 first on Windows, where the server is
    /// reachable over IPv4 only, and every connection then pays a failed attempt before retrying.
    /// </summary>
    private const string ServerConnectionString = "Host=127.0.0.1;Port=5432;Username=lancache;Password=lancache";

    /// <summary>
    /// Holds the test schemas. Named apart from the "lancache" database so a developer's own
    /// installation never has tables created or dropped in it.
    /// </summary>
    private const string DatabaseName = "lancache_tests";

    private static readonly SemaphoreSlim PreparationGate = new(1, 1);
    private static string? _createScript;

    private readonly string _schema;
    private readonly string _connectionString;

    private TestDatabase(string schema, string connectionString, DbContextOptions<AppDbContext> options)
    {
        _schema = schema;
        _connectionString = connectionString;
        Options = options;
        Factory = new TestDbContextFactory(options);
    }

    public string ConnectionString => _connectionString;

    public string Schema => _schema;

    public DbContextOptions<AppDbContext> Options { get; }

    public TestDbContextFactory Factory { get; }

    public static async Task<TestDatabase> CreateAsync()
    {
        var createScript = await PrepareAsync();
        var schema = $"test_{Guid.NewGuid():N}";
        await ExecuteAsync(DatabaseConnectionString, $"CREATE SCHEMA \"{schema}\"");

        // The schema in front is where the unqualified names in the create script land; "public"
        // stays on the path behind it so the citext type the model uses still resolves. The pool is
        // kept small and cleared on disposal because a schema of its own means a connection string
        // of its own, and PostgreSQL only allows a hundred connections by default: around twenty
        // classes run at once, so a pool of five would reach that ceiling exactly and start failing
        // whichever test happened to ask for the next connection. No test opens more than two at a
        // time; they take a second context only after the first is disposed. The application name
        // marks every session on this schema, so disposal can end the ones a test left running.
        var connectionString = $"{DatabaseConnectionString};Search Path={schema},public;Maximum Pool Size=3;Application Name={schema}";
        await ExecuteAsync(connectionString, createScript);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
        return new TestDatabase(schema, connectionString, options);
    }

    public async Task DropPreferencesTableAsync()
    {
        await using var context = Factory.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("DROP TABLE \"UserPreferences\"");
    }

    /// <summary>The database refuses every delete of a row of <paramref name="table"/>, as a fault in that delete.</summary>
    public static async Task RefuseDeletesAsync(TestDbContextFactory contexts, string table)
    {
        await RefuseWritesAsync(contexts, table, "DELETE", "refuse_row_delete");
    }

    /// <summary>
    /// The database refuses the given <paramref name="writes"/> of a row of <paramref name="table"/>, for example
    /// <c>INSERT OR UPDATE</c>, until <see cref="AllowWritesAsync"/>.
    /// </summary>
    public static async Task RefuseWritesAsync(
        TestDbContextFactory contexts,
        string table,
        string writes,
        string trigger = "refuse_row_write")
    {
        var refusal = $$"""
            CREATE FUNCTION {{trigger}}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'the row % was refused', lower(TG_OP);
            END
            $$;
            CREATE TRIGGER {{trigger}} BEFORE {{writes}} ON "{{table}}"
                FOR EACH ROW EXECUTE FUNCTION {{trigger}}();
            """;
        await using var context = contexts.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(refusal);
    }

    /// <summary>Ends what <see cref="RefuseWritesAsync"/> started.</summary>
    public static async Task AllowWritesAsync(TestDbContextFactory contexts)
    {
        await using var context = contexts.CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("DROP FUNCTION refuse_row_write() CASCADE");
    }

    /// <summary>
    /// Options for a scratch database of its own on the same server, for a migration test that migrates from empty.
    /// The caller creates and drops it; CREATE DATABASE waits for a checkpoint, hence the long timeout and the retries.
    /// </summary>
    internal DbContextOptions<AppDbContext> ScratchOptions()
    {
        var connection = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Database = $"lancache_migration_tests_{Guid.NewGuid():N}",
            SearchPath = "public",
            Pooling = false,
            CommandTimeout = 120
        };
        return new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection.ConnectionString, options =>
                options.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null)).Options;
    }

    public async ValueTask DisposeAsync()
    {
        using (var connection = new NpgsqlConnection(_connectionString))
        {
            NpgsqlConnection.ClearPool(connection);
        }

        // A write a test started in the background and never awaited can still be running here, and
        // one that takes a lock after the drop took another deadlocks with it. Renaming first, as its
        // own statement, makes every later statement on the schema fail to find its tables before it
        // locks anything: a session opened after the sessions are ended, or one under another
        // application name. Ending the sessions then stops the statements already running.
        var dropped = $"{_schema}_dropped";
        await ExecuteAsync(DatabaseConnectionString, $"ALTER SCHEMA \"{_schema}\" RENAME TO \"{dropped}\"");
        await ExecuteAsync(
            DatabaseConnectionString,
            $"SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE application_name = '{_schema}'");
        await ExecuteAsync(DatabaseConnectionString, $"DROP SCHEMA \"{dropped}\" CASCADE");
    }

    private static string DatabaseConnectionString => $"{ServerConnectionString};Database={DatabaseName}";

    /// <summary>
    /// Creates the shared database and works out the create script, once for the whole test run. The
    /// script is generated rather than the model creator called because EF Core skips creation when
    /// the database already holds tables, and after the first schema it always does.
    /// </summary>
    private static async Task<string> PrepareAsync()
    {
        await PreparationGate.WaitAsync();
        try
        {
            if (_createScript is null)
            {
                await CreateDatabaseAsync();

                // Installed once in "public" and left there. The create script asks for it too, but
                // an extension belongs to the database rather than the schema, so a test dropping
                // its own schema would take everyone else's citext with it.
                await ExecuteAsync(DatabaseConnectionString, "CREATE EXTENSION IF NOT EXISTS citext SCHEMA public");

                await using var context = new AppDbContext(
                    new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(DatabaseConnectionString).Options);
                _createScript = context.Database.GenerateCreateScript()
                    + "\n"
                    + AppDbContext.LogEntriesLowerServiceIndexSql
                    + "\n";
            }

            return _createScript;
        }
        finally
        {
            PreparationGate.Release();
        }
    }

    private static async Task CreateDatabaseAsync()
    {
        await using var connection = new NpgsqlConnection($"{ServerConnectionString};Database=postgres");
        await connection.OpenAsync();
        await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection);
        exists.Parameters.AddWithValue("name", DatabaseName);
        if (await exists.ExecuteScalarAsync() is null)
        {
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", connection);
            await create.ExecuteNonQueryAsync();
        }
    }

    internal static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
