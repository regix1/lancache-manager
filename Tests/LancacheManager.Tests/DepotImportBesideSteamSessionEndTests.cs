using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using SteamKit2;

namespace LancacheManager.Tests;

/// <summary>
/// A GitHub import, a local-file import and "apply to downloads" never use the Steam session. A user who signs out of
/// Steam, or whose Steam session ends, while one of them runs must see it finish.
/// </summary>
public sealed class DepotImportBesideSteamSessionEndTests
{
    private const string GitHubImport = "GitHub import";
    private const string LocalImport = "local-file import";
    private const string ApplyToDownloads = "apply to downloads";
    private const string SignOut = "a Steam sign-out";
    private const string SessionReplaced = "a replaced Steam session";

    [Theory]
    [InlineData(GitHubImport, SignOut)]
    [InlineData(GitHubImport, SessionReplaced)]
    [InlineData(LocalImport, SignOut)]
    [InlineData(LocalImport, SessionReplaced)]
    [InlineData(ApplyToDownloads, SignOut)]
    [InlineData(ApplyToDownloads, SessionReplaced)]
    public async Task ADepotRunThatDoesNotUseSteam_FinishesWhenTheSteamSessionEndsAsync(string kind, string sessionEnd)
    {
        await using ForceStoppedCrawlHost host = await ForceStoppedCrawlHost.CreateAsync();
        TimeSpan timeout = ForceStoppedCrawlHost.Timeout;
        var tracker = (UnifiedOperationTracker)CacheScanGateHarness.GetField(host.Service, "_operationTracker")!;
        var storage = (SteamAuthStorageService)CacheScanGateHarness.GetField(host.Service, "_steamAuthRepository")!;
        SteamSignOutAtDepotRunEndTests.SignIn(storage);
        CacheScanGateHarness.SetField(host.Service, "_sessionAuthVersion", storage.GetIntegrationSnapshot().Version);
        host.WriteDepotFile();
        host.SteamApi.PublishDepotFile();

        // The run is held while it reads the mappings table, so the Steam session ends in the middle of it.
        host.ReadGate.ArmRowRead();
        Task run = kind switch
        {
            GitHubImport => host.Service.ImportFromGitHubAsync(notice: new RunNotice(NotificationMode.All, RunTrigger.Manual)),
            LocalImport => host.Service.ImportFromLocalFileAsync(
                new RunNotice(NotificationMode.All, RunTrigger.Manual),
                new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously),
                CancellationToken.None),
            _ => host.Service.ManuallyApplyDepotMappingsAsync()
        };
        await Task.WhenAny(host.ReadGate.Entered.Task, run).WaitAsync(timeout);
        Assert.True(host.ReadGate.Entered.Task.IsCompleted, $"The {kind} ended before it read the mappings table, so {sessionEnd} never met it");
        Guid operationId = host.RunningCrawlId;

        if (sessionEnd == SignOut)
        {
            await host.Service.LogoutAsync().WaitAsync(timeout);
            Assert.Null(storage.GetAuthData().RefreshToken);
        }
        else
        {
            var callback = (SteamUser.LoggedOffCallback)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(SteamUser.LoggedOffCallback));
            typeof(SteamUser.LoggedOffCallback).GetProperty(nameof(SteamUser.LoggedOffCallback.Result))!
                .SetValue(callback, EResult.LogonSessionReplaced);
            SteamSessionPolicyTests.Invoke(host.Service, "OnLoggedOff", callback);
        }

        host.ReadGate.Open();
        Exception? failure = await Record.ExceptionAsync(() => run.WaitAsync(timeout));
        OperationStatus? status = tracker.GetOperation(operationId)?.Status;

        Assert.True(failure is null && status == OperationStatus.Completed,
            $"The {kind} does not use the Steam session, yet {sessionEnd} while it ran ended it as {status} " +
            $"({failure?.GetType().Name}); it must run to its end");
    }
}
