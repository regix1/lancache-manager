using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static LancacheManager.Tests.StepCancelRacingItsEndTests;

namespace LancacheManager.Tests;

/// <summary>
/// An X on a step of a multi-step run stops the run, whenever the step ends and whenever the next step links to it,
/// and its answer never says the run already finished while a next step is still to run. A Force Stop on a running
/// step reaches the next step the same way an X does.
/// </summary>
public sealed class StepStopBesideItsHandOffTests
{
    private enum CancelOrder
    {
        StepEndsAndLinksBeforeTheCancel,
        StepEndsBeforeTheCancelAndLinksAfterIt,
        StepEndsWhileTheCancelRunsAndLinksAfterIt,
        StepEndsAndLinksWhileTheCancelRuns
    }

    [Fact]
    public void ACancelOfAStepNeverAnswersAlreadyFinishedWhileItsNextStepIsToRun()
    {
        var wrong = new List<string>();

        foreach (var order in Enum.GetValues<CancelOrder>())
        {
            var tracker = NewTracker();
            var step = RegisterStep(tracker, "steam");
            tracker.ExpectNextStep(step);
            Guid? next = null;
            bool? nextStartedCanceled = null;

            void EndAndLink()
            {
                tracker.CompleteOperation(step, success: true);
                next = RegisterStep(tracker, "epic");
                nextStartedCanceled = tracker.HandOffStep(step, next);
            }

            switch (order)
            {
                case CancelOrder.StepEndsAndLinksBeforeTheCancel:
                    EndAndLink();
                    break;
                case CancelOrder.StepEndsBeforeTheCancelAndLinksAfterIt:
                    tracker.CompleteOperation(step, success: true);
                    break;
                case CancelOrder.StepEndsWhileTheCancelRunsAndLinksAfterIt:
                    tracker.CancelMarked = () => tracker.CompleteOperation(step, success: true);
                    break;
                case CancelOrder.StepEndsAndLinksWhileTheCancelRuns:
                    tracker.CancelMarked = EndAndLink;
                    break;
            }

            var answer = tracker.CancelOperation(step);
            tracker.CancelMarked = null;
            if (next is null)
            {
                next = RegisterStep(tracker, "epic");
                nextStartedCanceled = tracker.HandOffStep(step, next);
            }

            var nextStopped = nextStartedCanceled == true || tracker.GetOperation(next.Value)!.Canceled;
            if (answer == OperationCancelResult.AlreadyFinished || !nextStopped)
            {
                wrong.Add($"{order}: answer={answer}, nextStepStopped={nextStopped}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            "an X on a step whose next step was still to run answered that the run already finished or left the next step running:\n"
            + string.Join("\n", wrong));
    }

    [Fact]
    public async Task AForceStopOfARunningStepStartsItsNextStepCanceledAsync()
    {
        var tracker = NewTracker();
        var step = RegisterStep(tracker, "steam");
        tracker.ExpectNextStep(step);
        var cancellation = new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance);

        Assert.True(await cancellation.ForceKillAsync(step));
        // The step's work was already done, so its owner reports its own ending and not a cancel.
        tracker.CompleteOperation(step, success: true);

        Assert.True(tracker.HandOffStep(step, RegisterStep(tracker, "epic")),
            "a Force Stop on a running step let the run's next step start without the stop");
    }
}
