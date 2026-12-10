using LancacheManager.Middleware;
using LancacheManager.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace LancacheManager.Tests;

/// <summary>
/// A schedule's Run button and the schedule's delete can land in any order. Whatever the order, Run answers what
/// happened to that schedule: not found once the schedule is gone when Run looks for it or claims it, and accepted
/// when the run was claimed first. It never answers "already running" for a schedule nobody is running, which the
/// page shows as no error at all.
/// </summary>
public sealed class ScheduledPrefillRunDeletedScheduleTests
{
    public enum DeleteMoment
    {
        BeforeTheRun,
        BetweenTheLookupAndTheClaim,
        AfterTheRun
    }

    [Fact]
    public async Task RunService_TheScheduleDeletedInEveryOrder_AnswersNotFoundOrAcceptedAsync()
    {
        var broken = new List<string>();
        foreach (var moment in Enum.GetValues<DeleteMoment>())
        {
            using var test = new ScheduledPrefillConfigControllerTests.Harness();
            test.Controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            var scheduleId = test.State.GetScheduledPrefillConfig().Steam.Schedules[0].Id;
            // A second schedule, so the one under test is not the service's last and may be deleted.
            await test.Controller.CreateScheduleAsync(
                PrefillPlatform.Steam, ScheduledPrefillConfigControllerTests.Schedule(Guid.NewGuid(), "Second"));
            Task<Exception?> DeleteAsync() => Record.ExceptionAsync(() => test.Controller.DeleteScheduleAsync(PrefillPlatform.Steam, scheduleId));

            Exception? deleteRefused = null;
            if (moment == DeleteMoment.BeforeTheRun)
                deleteRefused = await DeleteAsync();
            else if (moment == DeleteMoment.BetweenTheLookupAndTheClaim)
            {
                test.Tracker.BeforeActiveRead = () =>
                {
                    test.Tracker.BeforeActiveRead = null;
                    deleteRefused = DeleteAsync().GetAwaiter().GetResult();
                };
            }

            // A direct call skips GlobalExceptionMiddleware, which answers a NotFoundException with 404 and a
            // ConflictException with 409, so a thrown one counts as that answer.
            int? status;
            string answer;
            try
            {
                var result = await test.Controller.RunService(PrefillPlatform.Steam, scheduleId);
                status = (result as IStatusCodeActionResult)?.StatusCode;
                answer = result.GetType().Name;
            }
            catch (NotFoundException ex)
            {
                status = StatusCodes.Status404NotFound;
                answer = ex.GetType().Name;
            }
            catch (ConflictException ex)
            {
                status = StatusCodes.Status409Conflict;
                answer = ex.GetType().Name;
            }
            if (moment == DeleteMoment.AfterTheRun)
                deleteRefused = await DeleteAsync();

            var expected = moment == DeleteMoment.AfterTheRun ? StatusCodes.Status202Accepted : StatusCodes.Status404NotFound;
            if (moment != DeleteMoment.AfterTheRun && deleteRefused is not null)
                broken.Add($"{moment}: the delete was refused ({deleteRefused.Message}), so this order proves nothing");
            else if (status != expected)
            {
                broken.Add($"{moment}: Run answered {(status is { } code ? code.ToString() : answer)}, expected {expected}"
                    + (status == StatusCodes.Status409Conflict ? ", saying the deleted schedule is already running" : string.Empty));
            }
        }

        Assert.True(broken.Count == 0, string.Join(Environment.NewLine, broken));
    }
}
