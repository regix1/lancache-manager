using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using Microsoft.Extensions.DependencyInjection;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled run that ends with no work names why on its card. Only a run whose every game another run was
/// downloading names that other run; the daemon marks it with the reason "skippedOverlap".
/// </summary>
public sealed class ScheduledPrefillNothingToDownloadTests
{
    private const string OverlapKey = "prefill.runs.overlap";

    // The game reasons are the ones the daemon gives each skipped game: "skippedOverlap" for a game another run
    // downloads, none for a game with nothing to download (no files for the chosen operating system).
    [Theory]
    [InlineData("skippedOverlap,skippedOverlap", true)]
    [InlineData(",", false)]
    [InlineData("skippedOverlap,", false)]
    public async Task ARunWithNoWorkNamesAnotherRunOnlyWhenOneExistedAsync(string gameReasons, bool anotherRun)
    {
        await using var fixture = await RunFixture.CreateAsync(persistent: true);
        using var services = new ServiceCollection().AddSingleton(fixture.Daemon).BuildServiceProvider();
        using var scheduler = ScheduledPrefillRecoveryTests.CreateScheduler(services);
        var serviceRun = ScheduledPrefillRecoveryTests.MakeRun(
            "20", ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam));
        serviceRun.ServiceConfig.SelectedAppIds.Add("30");
        var task = (Task<ScheduledPrefillServiceRunResult>)typeof(ScheduledPrefillService)
            .GetMethod("RunAndStampServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(scheduler, [serviceRun, DispatchProxy.Create<IUnifiedOperationTracker, NullReturningProxy>(),
                services, DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
                ScheduledPrefillConfigFactory.CreateDefault(), true, null, CancellationToken.None])!;
        await fixture.RefreshAsync();
        var run = fixture.Daemon.GetRun(fixture.Session.Id, serviceRun.OperationId)!;

        fixture.Client.Set(run, "completed", 0, "skipped");
        var page = fixture.Client.Pages[run.PrefillRunId];
        var games = gameReasons.Split(',').Zip(run.Options.AppIds!, (reason, appId) => new DaemonRunItem
        {
            AppId = appId,
            State = "completed",
            Result = "skipped",
            Reason = reason.Length == 0 ? null : reason,
            Sequence = page.Operation.Sequence
        }).ToArray();
        fixture.Client.Pages[run.PrefillRunId] = page with
        {
            Operation = page.Operation with
            {
                SkippedApps = games.Length,
                TotalApps = games.Length,
                Reason = anotherRun ? "skippedOverlap" : null
            },
            Items = games
        };
        await fixture.RefreshAsync();

        Assert.Equal(ScheduledPrefillServiceRunResult.Skipped, await task.WaitAsync(TimeSpan.FromSeconds(5)));
        var stageKey = serviceRun.State.Snapshot.StageKey;
        Assert.True(anotherRun == (stageKey == OverlapKey),
            $"the card of a run with no work names '{stageKey}'; every game overlapped another run: {anotherRun}");
        Assert.True(LocaleKeys.TranslatedInBothLocales(stageKey!), $"'{stageKey}' has no text in both locale files");
    }
}
