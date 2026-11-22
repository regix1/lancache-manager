using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using static LancacheManager.Infrastructure.Utilities.SignalRNotifications;

namespace LancacheManager.Tests;

/// <summary>
/// A database reset of the depot mappings that meets the depot key held by another write gives up after its wait and
/// ends failed. Its card then says, in the reader's language, that another task holds what the reset needs, the way
/// the depot mapping cards say it, and never shows the exception's English text inside the localized line.
/// </summary>
[Collection(nameof(DepotOwnerLockCollection))]
public sealed class DatabaseResetBusyDepotKeyTests
{
    [Fact]
    public async Task AResetThatMeetsAHeldDepotKeyEndsOnATranslatedBusyLineAsync()
    {
        await using var database = await TestDatabase.CreateAsync();
        var notifications = DispatchProxy.Create<ISignalRNotificationService, RecordingNotificationProxy>();
        var sent = (RecordingNotificationProxy)(object)notifications;
        await using var serviceContext = await database.Factory.CreateDbContextAsync();
        await using var app = DatabaseResetSessionsClearedTests.NewApp();
        var (service, tracker, operationId) = DatabaseResetSessionsClearedTests.NewReset(
            database, serviceContext, app, notifications);
        var holder = await DepotOwnerLockTests.HoldKeyAsync(database);

        var reset = Task.Run(() => DatabaseResetSessionsClearedTests.RunResetAsync(
            service, operationId, ["SteamDepotMappings"], CancellationToken.None));
        Assert.True(await DepotKeyWaitBoundTests.EndsWithinTheBoundAsync(reset, holder),
            "the depot mapping reset was still waiting for the held depot key, so it never reached its failed card");
        Assert.Equal(OperationStatus.Failed, tracker.GetOperation(operationId)!.Status);

        var englishText = new LockBusyException(new TimeoutException()).Message;
        var cards = new List<(string Event, string StageKey, IReadOnlyDictionary<string, object?>? Context)>();
        foreach (var call in sent.Invocations.Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync)))
        {
            if (call.Args[1] is DatabaseResetProgress { Status: OperationStatus.Failed } progress)
                cards.Add(("failed progress report", progress.StageKey, progress.Context));
            else if (call.Args[1] is DatabaseResetComplete { Success: false } complete)
                cards.Add(("reset ending", complete.StageKey, complete.Context));
        }
        Assert.True(cards.Count > 0, "the failed reset sent neither a failed progress report nor a failed ending");

        var wrong = new List<string>();
        foreach (var (sentEvent, stageKey, context) in cards)
        {
            if (!LocaleKeys.TranslatedInBothLocales(stageKey))
                wrong.Add($"the {sentEvent} names {stageKey}, which is not a line in both en and zh");
            var english = context?
                .Where(entry => entry.Value?.ToString()?.Contains(englishText, StringComparison.Ordinal) == true)
                .Select(entry => entry.Key)
                .ToList() ?? [];
            if (english.Count > 0)
                wrong.Add($"the {sentEvent} draws {stageKey} with {string.Join(", ", english)} = \"{englishText}\", "
                    + "so the zh card reads the English exception text");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }
}
