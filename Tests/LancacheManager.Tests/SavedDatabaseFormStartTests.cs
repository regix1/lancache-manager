using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LancacheManager.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// The external database form saves a sign-in its database accepted. When the start script is refused that file, it
/// leaves the container template's user, port and database name in the environment while the app can read the file.
/// The app must then start on the database that was typed in the form; an operator's own value stays.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class SavedDatabaseFormStartTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAppStartsOnTheDatabaseTypedInTheFormAsync(bool operatorNamesUserAndDatabase)
    {
        await using TestDatabase fixture = await TestDatabase.CreateAsync();
        await using var context = new AppDbContext(fixture.ScratchOptions());
        string connection = context.Database.GetConnectionString()!;
        await context.Database.MigrateAsync();
        var server = new NpgsqlConnectionStringBuilder(connection);
        string database = server.Database!;
        string role = "lm_form_" + Guid.NewGuid().ToString("N")[..12];
        string password = Guid.NewGuid().ToString("N");
        string root = Path.Combine(Path.GetTempPath(), $"lm-saved-form-{Guid.NewGuid():N}");
        string credentialsPath = Path.Combine(root, "data", "config", "postgres-credentials.json");

        // The server of the form listens on a port of its own, which this relay stands in for.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        Task relay = RelayAsync(listener, server.Host!, server.Port, stop.Token);
        try
        {
            await TestDatabase.ExecuteAsync(
                fixture.ConnectionString, $"CREATE ROLE {role} SUPERUSER LOGIN PASSWORD '{password}'");
            Directory.CreateDirectory(Path.GetDirectoryName(credentialsPath)!);
            await File.WriteAllTextAsync(credentialsPath, JsonSerializer.Serialize(new
            {
                username = operatorNamesUserAndDatabase ? "form_user" : role,
                password,
                host = "127.0.0.1",
                port,
                database = operatorNamesUserAndDatabase ? "form_database" : database
            }), stop.Token);

            // The variables as the container has them: no host and no password, and the template's other three.
            var environment = new NpgsqlConnectionStringBuilder
            {
                Username = operatorNamesUserAndDatabase ? role : "lancache",
                Port = 5432,
                Database = operatorNamesUserAndDatabase ? database : "lancache"
            };
            NpgsqlConnectionStringBuilder? used = null;
            Exception? refusal = await Record.ExceptionAsync(async () =>
            {
                using var host = new EndpointAuthorizationHost(
                    databaseConnection: environment.ConnectionString,
                    temporaryRoot: root);
                await using AppDbContext app = await host.Application.Services
                    .GetRequiredService<IDbContextFactory<AppDbContext>>()
                    .CreateDbContextAsync(stop.Token);
                used = new NpgsqlConnectionStringBuilder(app.Database.GetConnectionString()!);
            });

            Assert.True(refusal is null,
                $"The app does not start after the database form was saved: {refusal?.GetBaseException().Message}");
            Assert.Equal($"{role}@127.0.0.1:{port}/{database}", $"{used!.Username}@{used.Host}:{used.Port}/{used.Database}");
        }
        finally
        {
            await stop.CancelAsync();
            await relay;
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            NpgsqlConnection.ClearAllPools();
            await HistoryImportSource.DropSourceAsync(connection);
            await TestDatabase.ExecuteAsync(fixture.ConnectionString, $"DROP ROLE IF EXISTS {role}");
        }
    }

    internal static async Task RelayAsync(TcpListener listener, string host, int port, CancellationToken cancellationToken)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
                connections.Add(CarryAsync(client));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Task.WhenAll(connections);
        }

        async Task CarryAsync(TcpClient client)
        {
            using (client)
            using (var server = new TcpClient())
            {
                try
                {
                    await server.ConnectAsync(host, port, cancellationToken);
                    NetworkStream near = client.GetStream();
                    NetworkStream far = server.GetStream();
                    Task ended = await Task.WhenAny(
                        near.CopyToAsync(far, cancellationToken), far.CopyToAsync(near, cancellationToken));
                    await ended;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // One side dropped the connection, or the test ended; disposing both sides closes it.
                }
            }
        }
    }
}
