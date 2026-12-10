using System.Reflection;
using System.Text.Json;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LancacheManager.Tests;

/// <summary>
/// Two database password saves with different passwords arrive together. Each changes the role's password and then
/// writes the credentials file the app signs in with on its next start, so when one save is held between its two
/// writes while the other runs, the file and the role must still end on the same password.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ConcurrentSetupCredentialsTests : IDisposable
{
    private const string FirstPassword = "Alpha-Setup-2026x";
    private const string SecondPassword = "Bravo-Setup-2026y";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SaveWindow = TimeSpan.FromSeconds(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "concurrent-setup-credentials-" + Guid.NewGuid().ToString("N"));

    public ConcurrentSetupCredentialsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TwoPasswordSavesTogetherLeaveTheFileAndTheRoleOnOnePasswordAsync()
    {
        var wrong = new List<string>();
        await using var database = await TestDatabase.CreateAsync();
        var previousMode = Environment.GetEnvironmentVariable("POSTGRES_MODE");
        Environment.SetEnvironmentVariable("POSTGRES_MODE", "embedded");
        try
        {
            foreach (var firstHeldAcrossTheSecond in new[] { true, false })
            {
                var label = firstHeldAcrossTheSecond
                    ? "the second save runs while the first is between its two writes"
                    : "the second save runs after the first";
                var role = "setup_race_" + Guid.NewGuid().ToString("N")[..12];
                await TestDatabase.ExecuteAsync(database.ConnectionString, $"CREATE ROLE {role} LOGIN PASSWORD 'Initial-Setup-2026z'");
                try
                {
                    var root = Path.Combine(_root, role);
                    Directory.CreateDirectory(root);
                    var paths = DispatchProxy.Create<IPathResolver, PathResolverProxy>();
                    ((PathResolverProxy)(object)paths).Root = root;
                    var keys = new ApiKeyService(NullLogger<ApiKeyService>.Instance, StateTestMethods.Configuration(root, authenticationEnabled: true), paths);

                    // The first save stops at the first entry its log gets, which it writes once its role change is done.
                    var firstLog = new CapturingLogger<SetupController>();
                    var atHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var release = new ManualResetEventSlim(!firstHeldAcrossTheSecond);
                    firstLog.OnLogged = entry =>
                    {
                        if (entry.Level == LogLevel.Information && atHold.TrySetResult())
                        {
                            release.Wait(Bound);
                        }
                    };

                    var first = Task.Run(() => SaveAsync(database, keys, paths, root, firstLog, role, FirstPassword));
                    await Task.WhenAny(atHold.Task, first).WaitAsync(Bound);
                    Assert.True(atHold.Task.IsCompleted, $"{label}: the first save wrote no log entry after its role change");
                    if (!firstHeldAcrossTheSecond)
                    {
                        await first.WaitAsync(Bound);
                    }

                    var second = Task.Run(() => SaveAsync(
                        database, keys, paths, root, new CapturingLogger<SetupController>(), role, SecondPassword));
                    await Task.WhenAny(second, Task.Delay(SaveWindow));
                    release.Set();
                    var answers = await Task.WhenAll(first, second).WaitAsync(Bound);
                    Assert.All(answers, answer => Assert.IsType<OkObjectResult>(answer.Result));

                    var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(
                        await File.ReadAllTextAsync(paths.GetPostgresCredentialsPath()))!["password"];
                    var signsIn = await SignsInAsync(database, role, stored);
                    var otherSignsIn = await SignsInAsync(database, role, stored == FirstPassword ? SecondPassword : FirstPassword);
                    Assert.False(signsIn && otherSignsIn, $"{label}: the role signs in with either password, so the check proves nothing");
                    if (!signsIn)
                    {
                        wrong.Add($"{label}: the credentials file holds the {(stored == FirstPassword ? "first" : "second")} "
                            + "password but the role takes only the other");
                    }
                }
                finally
                {
                    await TestDatabase.ExecuteAsync(database.ConnectionString, $"DROP ROLE IF EXISTS {role}");
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("POSTGRES_MODE", previousMode);
        }

        Assert.True(wrong.Count == 0, "two database password saves together: " + string.Join("; ", wrong));
    }

    private static Task<ActionResult<SetupCredentialsResponse>> SaveAsync(
        TestDatabase database, ApiKeyService keys, IPathResolver paths, string root, ILogger<SetupController> logger,
        string role, string password)
    {
        var state = StateTestMethods.CreateStateService(Path.Combine(root, "state-" + Guid.NewGuid().ToString("N")));
        state.UpdateState(current =>
        {
            current.Access.Mode = AccountMode.Password;
            current.Access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        var controller = new SetupController(
            logger,
            paths,
            database.Factory,
            new AuthenticationHelper(keys, NullLogger<AuthenticationHelper>.Instance),
            // Never reached: the API key is presented, so no session or token is consulted.
            antiforgery: null!,
            new AccountClaimWindow(NullLogger<AccountClaimWindow>.Instance),
            new AccessService(state, StateTestMethods.Configuration(root, authenticationEnabled: true), dbContextFactory: null!))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Headers["X-Api-Key"] = keys.GetApiKey();
        return controller.SetCredentialsAsync(new SetupCredentialsRequest { Username = role, Password = password });
    }

    private static async Task<bool> SignsInAsync(TestDatabase database, string role, string password)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Username = role,
            Password = password,
            SearchPath = null,
            Pooling = false
        };
        try
        {
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            return true;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            return false;
        }
    }
}
