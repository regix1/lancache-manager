using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Tests;

/// <summary>
/// An admin turns "guests may prefill" on for a service and the page says that the save failed, with the switch still
/// off. No signed-in guest may hold a right that came from that save, and a prefill started with it stops. A right an
/// admin gave a guest before stays, and so does the prefill that runs on it.
/// </summary>
public sealed class FailedGuestPrefillSaveGivesNoRightTests : IDisposable
{
    private readonly GuestPrefillConfigOrderTests _install = new();

    public static TheoryData<PrefillPlatform> Services() => new(Enum.GetValues<PrefillPlatform>());

    [Theory]
    [MemberData(nameof(Services))]
    public async Task ASettingsFileThatCannotBeWrittenLeavesEveryGuestAsBeforeAsync(PrefillPlatform service)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        DateTime earlierEnd = DateTime.UtcNow.AddMinutes(40);
        Guid without = await SeedGuestAsync(database);
        Guid with = await SeedGuestAsync(database, guest => SetRight(guest, service, earlierEnd));
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        var saves = new GuestPrefillConfigOrderTests.GuestGrantSaves();
        AuthController controller = _install.NewController(database, saves, notifier);
        var containers = new RecordingContainerGateway();
        using PrefillDaemonServiceBase daemon =
            PrefillContainerOrchestrationTests.BuildDaemon(service, PrefillLoginRunTests.NewDeps(), containers);
        controller.HttpContext.RequestServices = new DaemonLookup { Daemons = { daemon } };
        DaemonSession own = PrefillContainerOrchestrationTests.AddGuest(daemon, containers, with);
        await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, service, enabled: false, hours: 2);

        // The guest starts a prefill as soon as the right is there, before the save has failed.
        DaemonSession? started = null;
        saves.AfterFirstGrant = async () =>
        {
            if (await RightOfAsync(database, without, service) is not null)
                started = PrefillContainerOrchestrationTests.AddGuest(daemon, containers, without);
        };
        _install._stateService.FailStateWrites = true;
        Exception? failure = await Record.ExceptionAsync(
            () => GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, service, enabled: true, hours: 3));

        Assert.NotNull(failure);
        Assert.False(_install.StoredDefault(service).Enabled);
        Assert.True(
            await RightOfAsync(database, without, service) is null,
            $"saving failed and the {service} switch is off, but the guest may prefill");
        AssertToldNoRight(notifier, without, service);
        Assert.False(
            started is not null && containers.ContainsContainer(started.ContainerId),
            $"the {service} prefill the guest started with the right of the failed save still runs");
        Assert.Equal(earlierEnd, (await RightOfAsync(database, with, service))!.Value, TimeSpan.FromSeconds(1));
        Assert.True(containers.ContainsContainer(own.ContainerId), $"the failed save stopped the {service} prefill of a guest who had the right before");

        saves.AfterFirstGrant = null;
        _install._stateService.FailStateWrites = false;
        await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, service, enabled: true, hours: 3);
        Assert.True(_install.StoredDefault(service).Enabled);
        Assert.True(await RightOfAsync(database, without, service) > DateTime.UtcNow, "saving again gave the guest no right");
    }

    /// <summary>One request turns on two services, and the second one's grant fails, so the whole save fails.</summary>
    [Theory]
    [InlineData(PrefillPlatform.BattleNet, PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Riot, PrefillPlatform.Steam)]
    [InlineData(PrefillPlatform.Riot, PrefillPlatform.BattleNet)]
    public async Task AFailedLaterServiceTakesTheEarlierRightBackAsync(PrefillPlatform refused, PrefillPlatform earlier)
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        Guid guest = await SeedGuestAsync(database);
        var notifier = new ScheduledRunReporterTests.CapturingNotificationService();
        var saves = new GuestPrefillConfigOrderTests.GuestGrantSaves();
        AuthController controller = _install.NewController(database, saves, notifier);
        controller.HttpContext.RequestServices = new DaemonLookup();
        foreach (PrefillPlatform service in new[] { PrefillPlatform.Steam, PrefillPlatform.BattleNet, PrefillPlatform.Riot })
            await GuestPrefillConfigOrderTests.SaveDefaultAsync(controller, service, enabled: false, hours: 2);

        saves.Refused = refused;
        Exception? failure = await Record.ExceptionAsync(() => controller.SetGuestPrefillConfigAsync(new GuestPrefillConfigRequest
        {
            EnabledByDefault = true,
            DurationHours = 3,
            BattleNetEnabledByDefault = true,
            BattleNetDurationHours = 3,
            RiotEnabledByDefault = refused == PrefillPlatform.Riot,
            RiotDurationHours = 3
        }));

        Assert.NotNull(failure);
        Assert.False(_install.StoredDefault(earlier).Enabled);
        Assert.True(
            await RightOfAsync(database, guest, earlier) is null,
            $"the save failed at {refused} and the {earlier} switch is off, but the guest may prefill from {earlier}");
        AssertToldNoRight(notifier, guest, earlier);
    }

    /// <summary>The guest's open page follows the pushes, so the last one about this right must not say it is on.</summary>
    private static void AssertToldNoRight(
        ScheduledRunReporterTests.CapturingNotificationService notifier, Guid guest, PrefillPlatform service)
    {
        // The pushes go out after the save answers.
        Assert.True(
            DefaultGuestPreferencesTests.WaitForPushes(() => LastPush() is not { } last
                || !DefaultGuestPreferencesTests.ReadPayload<bool>(last, "enabled")),
            $"the guest's page was last told that {service} is on");

        object? LastPush() => notifier.Events
            .Where(push => push.EventName == SignalREvents.GuestPrefillPermissionChanged
                && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "sessionId") == guest.ToString()
                && DefaultGuestPreferencesTests.ReadPayload<string>(push.Payload, "service") == service.ToString().ToLowerInvariant())
            .Select(push => push.Payload)
            .LastOrDefault();
    }

    private static async Task<DateTime?> RightOfAsync(TestDatabase database, Guid guest, PrefillPlatform service)
    {
        await using AppDbContext context = database.Factory.CreateDbContext();
        return SessionService.GetPrefillExpiresAt(await context.UserSessions.AsNoTracking().SingleAsync(row => row.Id == guest), service);
    }

    private static async Task<Guid> SeedGuestAsync(TestDatabase database, Action<UserSession>? change = null)
    {
        UserSession guest = GuestRateLockRaceTests.Guest(Guid.NewGuid());
        guest.ExpiresAtUtc = DateTime.UtcNow.AddHours(5);
        change?.Invoke(guest);
        await EventWindowLinkTests.SeedAsync(database, guest);
        return guest.Id;
    }

    internal static void SetRight(UserSession guest, PrefillPlatform service, DateTime endsAtUtc)
    {
        switch (service)
        {
            case PrefillPlatform.Steam: guest.SteamPrefillExpiresAtUtc = endsAtUtc; break;
            case PrefillPlatform.Epic: guest.EpicPrefillExpiresAtUtc = endsAtUtc; break;
            case PrefillPlatform.BattleNet: guest.BattleNetPrefillExpiresAtUtc = endsAtUtc; break;
            case PrefillPlatform.Riot: guest.RiotPrefillExpiresAtUtc = endsAtUtc; break;
            case PrefillPlatform.Xbox: guest.XboxPrefillExpiresAtUtc = endsAtUtc; break;
            default: throw new ArgumentOutOfRangeException(nameof(service));
        }
    }

    public void Dispose() => _install.Dispose();
}
