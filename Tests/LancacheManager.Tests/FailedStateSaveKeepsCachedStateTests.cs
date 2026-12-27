using System.Text.Json;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A settings write that does not reach disk is answered 503, which tells the person the change did not take. Every
/// setter that changes a nested part of the state must leave the state the app reads exactly as it was before the
/// failed write, or the app shows and acts on a change it reported as failed until the next restart.
/// </summary>
public sealed class FailedStateSaveKeepsCachedStateTests
{
    private const string Datasource = "alpha";
    private const string ServiceKey = "cacheSize";
    private const string Platform = "Steam";

    private sealed record Setter(string Name, Action<StateService> Before, Action<StateService> Change);

    private static readonly Action<StateService> Nothing = _ => { };

    private static Setter[] Setters() =>
    [
        new("SetLogPosition(position)", Nothing, state => state.SetLogPosition(42)),
        new("SetLogPosition(datasource, position)", Nothing, state => state.SetLogPosition(Datasource, 42)),
        new("SetLogTotalLines", Nothing, state => state.SetLogTotalLines(Datasource, 42)),
        new("SetLogSourcePositions", Nothing,
            state => state.SetLogSourcePositions(Datasource, new Dictionary<string, long> { ["access"] = 5 })),
        new("StartLogSeed", Nothing, state => state.StartLogSeed([Datasource])),
        new("StoreFirstStartTime", Nothing, state => state.StoreFirstStartTime()),
        new("RemoveLogSeedPending", state => state.StartLogSeed([Datasource]),
            state => state.RemoveLogSeedPending(Datasource)),
        new("ClearLogSourcePositions",
            state => state.SetLogSourcePositions(Datasource, new Dictionary<string, long> { ["access"] = 5, ["error"] = 6 }),
            state => state.ClearLogSourcePositions(Datasource, ["access"])),
        new("ClearLogProcessingPositions", state => state.SetLogPosition(Datasource, 7),
            state => state.ClearLogProcessingPositions()),
        new("SetLogIngestDiagnostics", Nothing,
            state => state.SetLogIngestDiagnostics(Datasource, new LogIngestDiagnostics { UnparsedLines = 3 })),
        new("RecordLogIngestPass", Nothing,
            state => state.RecordLogIngestPass(Datasource, new Dictionary<string, long> { ["access"] = 9 }, 10, null)),
        new("SetLogMissingSourcesWarning", Nothing, state => state.SetLogMissingSourcesWarning(Datasource, "missing")),
        new("SetServiceInterval", Nothing, state => state.SetServiceInterval(ServiceKey, 3)),
        new("ClearServiceInterval", state => state.SetServiceInterval(ServiceKey, 3),
            state => state.ClearServiceInterval(ServiceKey)),
        new("SetServiceCustomSchedule", Nothing,
            state => state.SetServiceCustomSchedule(ServiceKey, new CustomSchedule { Expression = "0 3 * * *", TimeZoneId = "UTC" })),
        new("ClearServiceCustomSchedule",
            state => state.SetServiceCustomSchedule(ServiceKey, new CustomSchedule { Expression = "0 3 * * *", TimeZoneId = "UTC" }),
            state => state.ClearServiceCustomSchedule(ServiceKey)),
        new("SetDatasourceCacheSizeOverride", state => state.SetDatasourceCacheSizeOverride("beta", 50),
            state => state.SetDatasourceCacheSizeOverride(Datasource, 100)),
        new("SetServiceRunOnStartup", Nothing, state => state.SetServiceRunOnStartup(ServiceKey, true)),
        new("ClearServiceRunOnStartup", state => state.SetServiceRunOnStartup(ServiceKey, true),
            state => state.ClearServiceRunOnStartup(ServiceKey)),
        new("SetServiceNotificationMode", Nothing, state => state.SetServiceNotificationMode(ServiceKey, NotificationMode.Silent)),
        new("ClearServiceNotificationMode", state => state.SetServiceNotificationMode(ServiceKey, NotificationMode.Silent),
            state => state.ClearServiceNotificationMode(ServiceKey)),
        new("SetServiceNotificationDisplayMode", Nothing,
            state => state.SetServiceNotificationDisplayMode(ServiceKey, NotificationDisplayMode.Condensed)),
        new("ClearServiceNotificationDisplayMode",
            state => state.SetServiceNotificationDisplayMode(ServiceKey, NotificationDisplayMode.Condensed),
            state => state.ClearServiceNotificationDisplayMode(ServiceKey)),
        new("SetScheduledPrefillServiceLastRun", Nothing,
            state => state.SetScheduledPrefillServiceLastRun(Platform, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))),
        new("SetScheduledPrefillServiceLastActualRun", Nothing,
            state => state.SetScheduledPrefillServiceLastActualRun(Platform, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc))),
        new("ClearScheduledPrefillServiceLastRun",
            state => state.SetScheduledPrefillServiceLastActualRun(Platform, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
            state => state.ClearScheduledPrefillServiceLastRun()),
        new("SetPrefillMarkingCursorUtc", Nothing,
            state => state.SetPrefillMarkingCursorUtc(Datasource, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)))
    ];

    [Fact]
    public void EverySetter_WhoseWriteFails_LeavesTheStateTheAppReadsUnchanged()
    {
        var setters = Setters();
        Assert.NotEmpty(setters);
        var changedAfterFailure = new List<string>();

        foreach (var setter in setters)
        {
            using var fixture = new IntegrationFixture();
            var state = fixture.State;
            setter.Before(state);
            var before = JsonSerializer.Serialize(state.GetState());

            state.FailWrites = true;
            Assert.Throws<ServiceUnavailableException>(() => setter.Change(state));
            state.FailWrites = false;

            if (JsonSerializer.Serialize(state.GetState()) != before)
            {
                changedAfterFailure.Add(setter.Name);
            }
        }

        Assert.True(changedAfterFailure.Count == 0,
            "the save failed with 503, but the app's state already holds the change of: " + string.Join(", ", changedAfterFailure));
    }

    /// <summary>Several settings saved as one: a failure between them stores none, and the next save works again.</summary>
    [Fact]
    public void AnUpdateThatStopsHalfWay_StoresNoneOfItsSettings()
    {
        using var fixture = new IntegrationFixture();
        StateService state = fixture.State;

        Assert.Throws<InvalidOperationException>(() => state.UpdateState((AppState _) =>
        {
            state.SetEpicGuestPrefillEnabledByDefault(true);
            throw new InvalidOperationException("stopped between two settings");
        }));
        Assert.False(state.GetEpicGuestPrefillEnabledByDefault(), "the setting before the failure was stored");

        state.SetXboxGuestPrefillEnabledByDefault(true);
        Assert.True(state.GetXboxGuestPrefillEnabledByDefault(), "a save after the failure is lost");
        Assert.False(state.GetEpicGuestPrefillEnabledByDefault(), "a later save brought the setting back");

        state.UpdateState((AppState _) =>
        {
            state.SetEpicGuestPrefillEnabledByDefault(true);
            state.SetXboxGuestPrefillEnabledByDefault(false);
        });
        Assert.Equal((true, false), (state.GetEpicGuestPrefillEnabledByDefault(), state.GetXboxGuestPrefillEnabledByDefault()));
    }
}
