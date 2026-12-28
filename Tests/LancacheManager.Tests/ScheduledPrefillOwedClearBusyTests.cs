using System.Net;
using Docker.DotNet;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.ScheduledPrefill;
using LancacheManager.Models;
using static LancacheManager.Tests.ScheduledPrefillServiceTests;
using Harness = LancacheManager.Tests.ScheduledPrefillWaitsForCacheRemovalTests.Harness;

namespace LancacheManager.Tests;

/// <summary>
/// A scheduled prefill that meets an unfinished persistent-container sign-out reports that the
/// container is busy and leaves its schedule due instead of failing and stamping it as run.
/// </summary>
public sealed class ScheduledPrefillOwedClearBusyTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("runNow")]
    [InlineData("dueTickDockerConnectsLater")]
    public async Task AnOwedSignOutRefusedByDockerReportsBusyAndKeepsScheduleDueAsync(string trigger)
    {
        string stateRoot = Path.Combine(Path.GetTempPath(), $"lcm-owed-busy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stateRoot);
        try
        {
            await using Harness test = await Harness.CreateAsync("daily");
            StateService daemonState = StateTestMethods.CreateStateService(stateRoot);
            daemonState.SetScheduledPrefillConfig(ScheduledPrefillConfigFactory.CreateDefault());
            daemonState.SetPersistentLoginClearOrder(PrefillPlatform.Steam, new PersistentLoginClearOrder(DateTime.UtcNow));

            string installId = daemonState.GetOrCreatePrefillInstallId();
            string volumeName = $"lancache-prefill-persistent-steam-{installId}";
            daemonState.SetPersistentPrefillVolume(PrefillPlatform.Steam, volumeName);
            bool startsDisconnected = trigger == "dueTickDockerConnectsLater";
            var gateway = new RecordingContainerGateway(available: !startsDisconnected)
            {
                ListRefusal = new DockerApiException(HttpStatusCode.InternalServerError, "daemon error"),
                OnRemoveVolume = () => throw new DockerApiException(HttpStatusCode.Conflict, "volume is in use")
            };
            gateway.Volumes.Add(volumeName);
            PrefillRunTests.SetField(test.Prefill.Daemon, "_stateService", daemonState);
            PrefillRunTests.SetField(test.Prefill.Daemon, "_containerGateway", gateway);
            PrefillRunTests.SetField(test.Prefill.Daemon, "_dockerStartWorkOwed", true);
            ScheduledPrefillRecoveryTests.EndSession(test.Prefill.Daemon, test.Prefill.Session);

            if (trigger == "runNow")
            {
                Guid? runId = test.Scheduler.TriggerServiceRun(
                    PrefillPlatform.Steam,
                    ScheduledPrefillConfigFactory.GetDefaultScheduleId(PrefillPlatform.Steam));
                Assert.NotNull(runId);
                await test.EndDetachedRunsAsync();
            }
            else
            {
                await InvokeExecuteWorkAsync(test.Scheduler).WaitAsync(Bound);
                await test.EndDetachedRunsAsync();
            }

            OperationRun run = Assert.Single(test.SteamRuns());
            ScheduledPrefillServiceRunState state = Assert.IsType<ScheduledPrefillServiceRunState>(
                test.Tracker.GetOperation(run.OperationId)!.Metadata);
            DateTime? lastRun = test.LastRun(PrefillPlatform.Steam);
            Assert.True(
                run.Status == "skipped"
                    && state.StageKey == "signalr.scheduledPrefill.skippedContainerBusy"
                    && lastRun == test.Basis,
                $"Expected skipped with signalr.scheduledPrefill.skippedContainerBusy and unchanged last run, got status={run.Status}, stageKey={state.StageKey}, lastRunChanged={lastRun != test.Basis}.");
            Assert.Equal(0, test.Prefill.Client.StartCount);
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }
}
