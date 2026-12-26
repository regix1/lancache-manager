using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// Every request made with the installation key runs as one shared administrator session. A program that reads the API
/// document with the key keeps doing so across restarts of the app, and the Users page counts each live session as a
/// person signed in, so it stays one session until the key changes. Then the old one goes.
/// </summary>
// The remembered session is a static field of the process, so this runs with the other classes that touch it.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ApiKeySessionAcrossRestartsTests
{
    private static readonly Dictionary<string, string?> _noVariables = [];

    [Fact]
    public async Task SeveralRestartsWithAKeyRequestLeaveOneAdministratorSignedInAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        var used = new HashSet<Guid>();
        int listed = 0;
        for (int start = 0; start < 4; start++)
        {
            await using SignInModeScene process = Restarted(installation);
            used.Add(await KeyRequestAsync(process));
            used.Add(await KeyRequestAsync(process));
            (_, listed) = await process.Sessions.GetActiveSessionsPagedAsync(page: 1, pageSize: 50);
        }

        Assert.True(listed == 1 && used.Count == 1,
            $"one program used the key in four starts of the app; the Users page lists {listed} signed-in administrators "
            + $"and the requests ran as {used.Count} different sessions");
    }

    /// <summary>
    /// The steps between the first request with the old key and the first with the new one, in every order a restart
    /// can fall into: before the change, after it, and both.
    /// </summary>
    [Theory]
    [InlineData("change")]
    [InlineData("restart", "change")]
    [InlineData("restart", "request", "change")]
    [InlineData("change", "restart")]
    [InlineData("restart", "change", "restart")]
    [InlineData("restart", "request", "change", "restart")]
    public async Task AfterTheKeyChangesNoSessionOfTheOldKeyIsLeftAsync(params string[] steps)
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount owner = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        await installation.SeedAsync(owner);
        string oldKey = installation.ApiKey.GetApiKey();
        var processes = new List<SignInModeScene> { Restarted(installation) };
        try
        {
            var before = new HashSet<Guid> { await KeyRequestAsync(processes[^1]) };
            foreach (string step in steps)
            {
                SignInModeScene process = processes[^1];
                switch (step)
                {
                    case "restart":
                        processes.Add(Restarted(installation));
                        break;
                    case "request":
                        before.Add(await KeyRequestAsync(process));
                        break;
                    default:
                        UserSession caller = (await process.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), owner)).Session;
                        Assert.IsType<OkObjectResult>(await process.Rotation(caller).RegenerateApiKeyAsync());
                        break;
                }
            }

            SignInModeScene last = processes[^1];
            Guid now = await KeyRequestAsync(last);

            Assert.DoesNotContain(now, before);
            Assert.Null(await last.Sessions.GetOrCreateApiKeySessionAsync(oldKey, new DefaultHttpContext()));
            Assert.Equal(now, Assert.Single(await last.Sessions.GetActiveSessionsAsync()).Id);
        }
        finally
        {
            foreach (SignInModeScene process in processes)
                await process.DisposeAsync();
        }
    }

    /// <summary>A full disk or a read-only data folder keeps nobody who holds the key out of the API document.</summary>
    [Fact]
    public async Task ARequestStillGetsItsSessionWhenTheSettingsFileCannotBeWrittenAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        ApiKeySessionTests.ResetSharedApiKeySession();
        OperationRepairTests.FailingStateService state =
            OperationRepairTests.CreateFailingStateService(Path.Combine(installation.Root, "read-only-state"));
        state.FailStateWrites = true;
        var sessions = new SessionService(
            installation.Database.Factory,
            installation.ApiKey,
            NullLogger<SessionService>.Instance,
            state,
            signalR: null!,
            new ConfigurationBuilder().Build());

        UserSession? first = await sessions.GetOrCreateApiKeySessionAsync(installation.ApiKey.GetApiKey(), new DefaultHttpContext());
        UserSession? second = await sessions.GetOrCreateApiKeySessionAsync(installation.ApiKey.GetApiKey(), new DefaultHttpContext());

        Assert.NotNull(first);
        Assert.Equal(first.Id, second?.Id);
        Assert.Single(await sessions.GetActiveSessionsAsync());
    }

    /// <summary>The same installation in a new process, which remembers no session.</summary>
    private static SignInModeScene Restarted(SignInModeScene installation)
    {
        ApiKeySessionTests.ResetSharedApiKeySession();
        return installation.Restart(_noVariables);
    }

    private static async Task<Guid> KeyRequestAsync(SignInModeScene process)
    {
        UserSession? session = await process.Sessions.GetOrCreateApiKeySessionAsync(process.ApiKey.GetApiKey(), new DefaultHttpContext());
        Assert.NotNull(session);
        return session.Id;
    }
}
