using LancacheManager.Controllers;
using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Infrastructure.Filters;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// What a change finds when the session that asked for it no longer counts by the time its action or its first write
/// begins.
/// </summary>
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class ChangeOfAnEndedSessionTests
{
    /// <summary>
    /// With sign-in off everybody shares one session. A change that began then and whose body arrives after sign-in was
    /// switched on is refused, also while the switch has not ended that session yet.
    /// </summary>
    [Fact]
    public async Task AChangeBegunWithSignInOffIsRefusedOnceSignInIsOnAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.CreateAsync(new Dictionary<string, string?>(), access =>
        {
            access.Mode = AccountMode.Unauthenticated;
            access.SetupVersion = AccessSettings.RequiredSetupVersion;
        });
        UserSession shared = (await scene.Sessions.GetOrCreateAuthDisabledAdminSessionAsync(new DefaultHttpContext()))!.Value.Session;

        Assert.Null(await RefusalAsync(scene, shared, HttpMethods.Post));

        scene.State.UpdateAccess(access => access.Mode = AccountMode.Password);
        Assert.NotNull(await scene.Sessions.GetLiveSessionAsync(shared.Id));
        Assert.IsType<ChallengeResult>(await RefusalAsync(scene, shared, HttpMethods.Post));
        Assert.Null(await RefusalAsync(scene, shared, HttpMethods.Get));
    }

    /// <summary>An import whose session ended before its first rows were stored ends as canceled and stores nothing.</summary>
    [Fact]
    public async Task AnImportOfAnEndedSessionEndsAsCanceledAsync()
    {
        await using SignInModeScene scene = await SignInModeScene.SignedInInstallationAsync();
        (UserSession owner, _) = await AccountDeletionEdgesTests.SeedOwnerAndMemberAsync(scene);
        await using TestDatabase source = await TestDatabase.CreateAsync();
        await using TestDatabase target = await HistoryImportStoredRowsTests.CreateTargetAsync();
        await using (AppDbContext older = source.Factory.CreateDbContext())
        {
            older.Downloads.Add(new Download
            {
                Service = "steam",
                ClientIp = "10.0.0.3",
                StartTimeUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EndTimeUtc = new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc)
            });
            await older.SaveChangesAsync();
        }
        using var processes = new ProcessManager(NullLogger<ProcessManager>.Instance);
        var tracker = new UnifiedOperationTracker(processes, NullLogger<UnifiedOperationTracker>.Instance);
        DataMigrationController controller = HistoryImportStoredRowsTests.CreateController(
            target, new ScheduledRunReporterTests.CapturingNotificationService(), tracker);
        controller.ControllerContext = InstallSettingPushOrderTests.Caller(owner, scene.App);
        await scene.Sessions.RevokeSessionAsync(owner.Id);

        IActionResult answer = await controller.ImportLancacheManagerAsync(HistoryImportStoredRowsTests.RequestFor(source));

        Assert.IsType<ChallengeResult>(answer);
        Assert.Equal("canceled", Assert.Single(tracker.GetRuns().Runs).Status);
        await using AppDbContext stored = target.Factory.CreateDbContext();
        Assert.False(await stored.Downloads.AnyAsync());
    }

    /// <summary>The answer the filter gives in place of the action, or null when the action runs.</summary>
    private static async Task<IActionResult?> RefusalAsync(SignInModeScene scene, UserSession session, string method)
    {
        HttpContext request = InstallSettingPushOrderTests.Caller(session, scene.App).HttpContext;
        request.Request.Method = method;
        var action = new ActionContext(request, new RouteData(), new ActionDescriptor { EndpointMetadata = [] });
        var executing = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), controller: new object());
        bool ran = false;
        await new LiveSessionFilter().OnActionExecutionAsync(executing, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(action, [], new object()));
        });
        Assert.Equal(executing.Result is null, ran);
        return executing.Result;
    }
}
