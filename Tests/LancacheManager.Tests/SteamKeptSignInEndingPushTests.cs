using System.Reflection;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamKit2;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Services;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A Steam sign-in kept for a Steam Guard code has no request running once the code prompt went back. Another admin's
/// Steam controls show "sign-in in progress" until an IntegrationLoginEnded push makes them read the status again, so
/// the kept attempt has to announce its end however it ends: by its window running out or by a cancel.
/// </summary>
public sealed class SteamKeptSignInEndingPushTests
{
    [Fact]
    public async Task AKeptSteamSignInAnnouncesItsEndWhenItsWindowRunsOutOrItIsCanceledAsync()
    {
        var silent = new List<string>();
        foreach (var cancel in new[] { true, false })
        {
            using var lifetime = new SteamLoginOperationLifetimeTests();
            var service = (SteamGuardCodeDuringPhoneWaitTests.HeldPhoneApprovalService)lifetime.CreateService(
                SteamLoginOperationLifetimeTests.CreateTracker(),
                serviceType: typeof(SteamGuardCodeDuringPhoneWaitTests.HeldPhoneApprovalService));
            // Steam answers the credentials with a code prompt, which keeps the attempt for that code.
            service.PhoneWait = new TaskCompletionSource<SteamKit2Service.CredentialsAuthPollOutcome>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            service.PhoneWait.SetResult(new SteamKit2Service.CredentialsAuthPollOutcome
            {
                Success = false,
                Result = new SteamKit2Service.AuthenticationResult { Success = false, RequiresTwoFactor = true }
            });
            var storage = SteamLoginOperationLifetimeTests.GetPrivateField<SteamAuthStorageService>(service, "_steamAuthRepository");
            // Only the window case gets a short window, so a window-end push cannot stand in for a missing cancel push.
            if (!cancel) storage.IntegrationLoginWindow = TimeSpan.FromSeconds(2);
            var notifications = DispatchProxy.Create<ISignalRNotificationService, ForceStoppedOwnerHost.HeldNotifications>();
            SteamLoginOperationLifetimeTests.SetPrivateField(service, "_notifications", notifications);
            var caller = new IntegrationCaller(null, null, false);

            var prompt = await service.AuthenticateAsync("steam-user", "password", caller: caller)
                .WaitAsync(TimeSpan.FromSeconds(15));
            var attemptId = Assert.IsType<Guid>(prompt.AttemptId);
            Assert.Equal("twoFactor", service.GetPendingLoginPrompt(attemptId));
            // The request's own push went out before its answer, so this waits for the next one.
            var ended = ((ForceStoppedOwnerHost.HeldNotifications)(object)notifications)
                .WhenSent(SignalREvents.IntegrationLoginEnded);

            if (cancel) service.CancelLogin(caller, attemptId);
            var announced = await Record.ExceptionAsync(() => ended.WaitAsync(TimeSpan.FromSeconds(15))) is null;
            if (!announced) silent.Add(cancel ? "a cancel" : "its window running out");
        }

        Assert.True(silent.Count == 0,
            $"a Steam sign-in kept for a code sent no IntegrationLoginEnded when it ended by {string.Join(" or by ", silent)}, " +
            "so other browsers keep showing the sign-in as in progress until a reload");
    }
}
