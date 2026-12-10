using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// "Has this service logged anything" is asked by every service removal and count, against a LogEntries table
/// that holds every logged request. The question is answered from an index that leads to the service's rows,
/// so asking it about a service with no rows reads a few pages, not the whole table or a whole index.
/// </summary>
public sealed class LoggedServiceQueryIndexTests
{
    private const int OtherServiceRows = 20_000;

    // A lookup that goes straight to the service's rows reads a handful of pages; a walk over every row of the
    // table, or of an index that does not lead with the service, reads hundreds at this size.
    private const int MostPagesForALookup = 30;

    [Fact]
    public async Task AskingWhetherAServiceLoggedAnythingReadsOnlyAFewPagesAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection,
            $"""
             INSERT INTO "LogEntries" ("Timestamp", "ClientIp", "Service", "Method", "Url", "StatusCode", "BytesServed",
                                       "CacheStatus", "Datasource", "CreatedAt")
             SELECT now() - make_interval(secs => n), '10.0.' || (n % 250) || '.' || (n % 200), 'epic', 'GET',
                    '/epic/chunk/' || n, 200, 1048576, 'HIT', 'default', now()
             FROM generate_series(1, {OtherServiceRows}) AS n;
             ANALYZE "LogEntries";
             """);

        var commands = new RecordingCommandInterceptor();
        var sent = new List<(string Text, List<(string Name, object? Value)> Parameters)>();
        commands.OnExecuting = command =>
        {
            if (!command.CommandText.Contains("LogEntries", StringComparison.Ordinal))
                return;
            sent.Add((command.CommandText, command.Parameters.Cast<DbParameter>()
                .Select(parameter => (parameter.ParameterName, parameter.Value)).ToList()));
        };
        var contexts = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(commands)
            .Options);
        var paths = new ServiceRemovalPathService(contexts, (IStateService)DispatchProxy.Create<IStateService, NullReturningProxy>());

        Assert.False(await paths.HasLoggedServiceUrlsAsync("steam"));

        var (text, parameters) = Assert.Single(sent);
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT) " + text, connection);
        foreach (var (name, value) in parameters)
            explain.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
        }

        // Each executed node reports the pages it and the nodes under it read; the largest of those is what the
        // query read. The "Planning:" section after them counts catalog pages, which are not the table's.
        var pages = plan.TakeWhile(line => !line.TrimStart().StartsWith("Planning", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, @"Buffers: shared(?: hit=(?<hit>\d+))?(?: read=(?<read>\d+))?"))
            .Where(match => match.Success)
            .Select(match => (match.Groups["hit"].Success ? int.Parse(match.Groups["hit"].Value) : 0)
                             + (match.Groups["read"].Success ? int.Parse(match.Groups["read"].Value) : 0))
            .DefaultIfEmpty(-1)
            .Max();
        Assert.True(pages >= 0, "The plan reported no page counts, so this test proves nothing:\n" + string.Join("\n", plan));
        Assert.True(pages <= MostPagesForALookup,
            $"Asking whether steam logged anything, beside {OtherServiceRows} rows of another service, read {pages} pages " +
            "because no index leads to a service's rows:\n" + string.Join("\n", plan));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
