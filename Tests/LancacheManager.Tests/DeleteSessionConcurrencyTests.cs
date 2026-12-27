using System.Data.Common;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services;
using LancacheManager.Hubs;
using LancacheManager.Infrastructure.Data;
using LancacheManager.Models;
using LancacheManager.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

// Ending or creating sessions touches the process-wide shared session state.
[Collection(nameof(EndpointAuthorizationCollection))]
public sealed class DeleteSessionConcurrencyTests
{
    [Fact]
    public async Task DeletingASessionRemovedJustBeforeTheDelete_ReturnsFalseAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount memberAccount = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(memberAccount);
        (_, UserSession memberSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), memberAccount);

        bool deletedElsewhere = false;
        async Task RemoveBeforeDeleteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!deletedElsewhere
                && command.CommandText.Contains("DELETE FROM \"UserSessions\"", StringComparison.Ordinal))
            {
                deletedElsewhere = true;
                await using AppDbContext other = new(installation.Database.Options);
                await other.UserSessions.Where(s => s.Id == memberSession.Id).ExecuteDeleteAsync(cancellationToken);
            }
        }

        TestDbContextFactory intercepted = new(new DbContextOptionsBuilder<AppDbContext>(installation.Database.Options)
            .AddInterceptors(new CleanupCommandGate
            {
                ReaderStarting = RemoveBeforeDeleteAsync,
                NonQueryStarting = RemoveBeforeDeleteAsync
            })
            .Options);
        ISignalRNotificationService notifications = installation.App.GetRequiredService<ISignalRNotificationService>();
        RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
        SessionService sessions = new(
            intercepted,
            installation.ApiKey,
            NullLogger<SessionService>.Instance,
            installation.State,
            notifications,
            installation.App.GetRequiredService<IConfiguration>(),
            connectionTrackingService: installation.App.GetRequiredService<ConnectionTrackingService>());

        int notificationsBefore = recorder.Invocations.Count;
        bool deleted = await sessions.DeleteSessionAsync(memberSession.Id);

        Assert.True(deletedElsewhere, "the delete command was never intercepted");
        Assert.False(deleted);
        Assert.Equal(notificationsBefore, recorder.Invocations.Count);
    }

    [Fact]
    public async Task DeleteSessionEndpointWhenRemovedJustBeforeTheDelete_AnswersNotFoundAsync()
    {
        await using SignInModeScene installation = await SignInModeScene.SignedInInstallationAsync();
        UserAccount ownerAccount = SignInModeScene.Account(Guid.NewGuid(), "owner", SessionType.Admin, mainAdmin: true);
        UserAccount memberAccount = SignInModeScene.Account(Guid.NewGuid(), "member", SessionType.User, mainAdmin: false);
        await installation.SeedAsync(ownerAccount);
        await installation.SeedAsync(memberAccount);
        (_, UserSession ownerSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), ownerAccount);
        (_, UserSession memberSession) = await installation.Sessions.CreateAccountSessionAsync(new DefaultHttpContext(), memberAccount);

        bool deletedElsewhere = false;
        async Task RemoveBeforeDeleteAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!deletedElsewhere
                && command.CommandText.Contains("DELETE FROM \"UserSessions\"", StringComparison.Ordinal))
            {
                deletedElsewhere = true;
                await using AppDbContext other = new(installation.Database.Options);
                await other.UserSessions.Where(s => s.Id == memberSession.Id).ExecuteDeleteAsync(cancellationToken);
            }
        }

        TestDbContextFactory intercepted = new(new DbContextOptionsBuilder<AppDbContext>(installation.Database.Options)
            .AddInterceptors(new CleanupCommandGate
            {
                ReaderStarting = RemoveBeforeDeleteAsync,
                NonQueryStarting = RemoveBeforeDeleteAsync
            })
            .Options);
        ISignalRNotificationService notifications = installation.App.GetRequiredService<ISignalRNotificationService>();
        RecordingNotificationProxy recorder = (RecordingNotificationProxy)(object)notifications;
        SessionService sessions = new(
            intercepted,
            installation.ApiKey,
            NullLogger<SessionService>.Instance,
            installation.State,
            notifications,
            installation.App.GetRequiredService<IConfiguration>(),
            connectionTrackingService: installation.App.GetRequiredService<ConnectionTrackingService>());
        SessionsController controller = new(
            sessions,
            notifications,
            installation.App.GetRequiredService<IServiceScopeFactory>(),
            installation.State)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Items["UserSession"] = ownerSession;

        ActionResult<MessageResponse> response = await controller.DeleteAsync(memberSession.Id);

        Assert.True(deletedElsewhere, "the delete command was never intercepted");
        Assert.IsType<NotFoundObjectResult>(response.Result);
        Assert.DoesNotContain(
            recorder.Invocations,
            call => call.Args.Length > 0 && Equals(call.Args[0], SignalREvents.UserSessionDeleted));
    }
}
