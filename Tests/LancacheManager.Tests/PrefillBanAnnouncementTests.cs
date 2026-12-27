using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// A ban is active until it is lifted, in its own answer and in the ban list, and every change to the
/// bans or the Steam Web API key reaches account holders only, never guests.
/// </summary>
public sealed class PrefillBanAnnouncementTests
{
    [Fact]
    public async Task ANewBanIsActiveUntilItIsLiftedAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        (PrefillAdminController controller, _) = PrefillCacheChangeTests.NewController(database.Options);
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };
        controller.HttpContext.RequestServices = new DaemonLookup();

        ActionResult<BannedPrefillUserDto> answer = await controller.BanByUsernameAsync(
            new BanByUsernameRequest { Username = "banned-player" });

        BannedPrefillUserDto ban = Assert.IsType<BannedPrefillUserDto>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        Assert.True(ban.IsActive);
        Assert.False(ban.IsLifted);
        Assert.True((await OnlyBanAsync()).IsActive);

        await controller.LiftBanAsync(ban.Id);

        BannedPrefillUserDto lifted = await OnlyBanAsync();
        Assert.False(lifted.IsActive);
        Assert.True(lifted.IsLifted);

        async Task<BannedPrefillUserDto> OnlyBanAsync()
        {
            ActionResult<List<BannedPrefillUserDto>> list = await controller.GetBansAsync(includeLifted: true);
            return Assert.Single(Assert.IsType<List<BannedPrefillUserDto>>(Assert.IsType<OkObjectResult>(list.Result).Value));
        }
    }

    [Fact]
    public async Task ABanAndItsLiftAreEachAnnouncedOnceToAdminsOnlyAsync()
    {
        await using TestDatabase database = await TestDatabase.CreateAsync();
        (PrefillAdminController controller, RecordingNotificationProxy recorder) =
            PrefillCacheChangeTests.NewController(database.Options);
        controller.HttpContext.Items["Session"] = new UserSession
        {
            Id = Guid.NewGuid(),
            SessionType = SessionType.Admin
        };
        controller.HttpContext.RequestServices = new DaemonLookup();

        ActionResult<BannedPrefillUserDto> answer = await controller.BanByUsernameAsync(
            new BanByUsernameRequest { Username = "banned-player" });
        BannedPrefillUserDto ban = Assert.IsType<BannedPrefillUserDto>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        Assert.Equal(1, AdminCalls(recorder, SignalREvents.PrefillBansChanged));
        Assert.Empty(recorder.Sent(SignalREvents.PrefillBansChanged));

        await controller.LiftBanAsync(ban.Id);
        Assert.Equal(2, AdminCalls(recorder, SignalREvents.PrefillBansChanged));
        Assert.Empty(recorder.Sent(SignalREvents.PrefillBansChanged));

        await controller.LiftBanAsync(ban.Id);
        Assert.Equal(2, AdminCalls(recorder, SignalREvents.PrefillBansChanged));
        Assert.Empty(recorder.Sent(SignalREvents.PrefillBansChanged));
    }

    [Fact]
    public async Task SteamWebApiKeyChangedRoutesToAdminGroupOnFireAndForgetSendAsync()
    {
        var sentGroups = new List<string>();
        var sentEvents = new List<string>();
        var reachedAll = false;
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IClientProxy proxy = CacheScanGateHarness.CreateProxy<IClientProxy>((method, args) =>
        {
            if (method.Name == nameof(IClientProxy.SendCoreAsync) && args is { Length: >= 1 } && args[0] is string eventName)
            {
                sentEvents.Add(eventName);
                delivered.TrySetResult();
            }
            return Task.CompletedTask;
        });
        IHubClients clients = CacheScanGateHarness.CreateProxy<IHubClients>((method, args) =>
        {
            if (method.Name == nameof(IHubClients.Group) && args is { Length: >= 1 } && args[0] is string groupName)
            {
                sentGroups.Add(groupName);
                return proxy;
            }
            if (method.Name == "get_All")
            {
                reachedAll = true;
                return proxy;
            }
            return proxy;
        });
        IHubContext<DownloadHub> downloadHub = CacheScanGateHarness.CreateProxy<IHubContext<DownloadHub>>((method, _) =>
            method.Name == "get_Clients" ? clients : null);

        var notifications = new SignalRNotificationService(
            downloadHub,
            DispatchProxy.Create<IHubContext<SteamDaemonHub>, NullReturningProxy>(),
            DispatchProxy.Create<IHubContext<EpicPrefillDaemonHub>, NullReturningProxy>(),
            DispatchProxy.Create<IHubContext<BattleNetDaemonHub>, NullReturningProxy>(),
            DispatchProxy.Create<IHubContext<RiotDaemonHub>, NullReturningProxy>(),
            DispatchProxy.Create<IHubContext<XboxPrefillDaemonHub>, NullReturningProxy>(),
            NullLogger<SignalRNotificationService>.Instance,
            serviceProvider: null!);

        notifications.NotifyAllFireAndForget(SignalREvents.SteamWebApiKeyChanged);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(reachedAll);
        Assert.Equal([DownloadHub.AdminGroup], sentGroups);
        Assert.Equal([SignalREvents.SteamWebApiKeyChanged], sentEvents);
    }

    private static int AdminCalls(RecordingNotificationProxy recorder, string eventName)
        => recorder.Invocations.Count(call =>
            call.Method == nameof(ISignalRNotificationService.NotifyAdminAsync)
            && call.Args.Length >= 1
            && (string?)call.Args[0] == eventName);
}
