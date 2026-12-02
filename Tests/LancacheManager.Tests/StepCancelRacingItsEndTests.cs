using LancacheManager.Core.Services;
using LancacheManager.Infrastructure.Utilities;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// An X on a step of a multi-step run can reach the server at the moment the step ends. The step may still end
/// green, and its token source may already be disposed when the cancel reaches it. Either way the run's next step
/// starts canceled and the answer never says the run already finished. A single-step operation that ends green in
/// that moment has nothing after it, so its answer says it already finished.
/// </summary>
public sealed class StepCancelRacingItsEndTests
{
    [Fact]
    public void AStepThatEndsGreenBeforeTheCancelReachesItsTokenKeepsTheCancelForTheNextStep()
    {
        var tracker = NewTracker();
        var step = RegisterStep(tracker, "steam");
        tracker.ExpectNextStep(step);
        // The step ends green, and the tracker disposes its token source, after the cancel marked the step and
        // before the cancel reaches the token.
        tracker.CancelMarked = () => tracker.CompleteOperation(step, success: true);

        var answer = tracker.CancelOperation(step);

        Assert.Equal(OperationCancelResult.KeptForNextStep, answer);
        Assert.True(tracker.HandOffStep(step, RegisterStep(tracker, "epic")),
            "The next step started without the cancel the X on the ended step sent");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStepThatEndsWithoutCanceledAfterItsCancelWasTakenStartsTheNextStepCanceled(bool stepSucceeded)
    {
        var tracker = NewTracker();
        var step = RegisterStep(tracker, "steam");
        tracker.ExpectNextStep(step);

        var answer = tracker.CancelOperation(step);
        // The step's work was already done, so its owner reports its own ending, green or red, and not a cancel.
        tracker.CompleteOperation(step, success: stepSucceeded);

        Assert.Equal(OperationCancelResult.Requested, answer);
        Assert.True(tracker.HandOffStep(step, RegisterStep(tracker, "epic")),
            "The next step started without the cancel the X on the step sent");
    }

    [Fact]
    public void ASingleStepOperationThatEndsGreenBeforeTheCancelReachesItsTokenAnswersAlreadyFinished()
    {
        var tracker = NewTracker();
        var operation = RegisterStep(tracker, "steam");
        tracker.CancelMarked = () => tracker.CompleteOperation(operation, success: true);

        Assert.Equal(OperationCancelResult.AlreadyFinished, tracker.CancelOperation(operation));
    }

    [Fact]
    public async Task AForceStopOfAnEndedStepBeforeTheNextStepLinksStartsTheNextStepCanceledAsync()
    {
        var tracker = NewTracker();
        var step = RegisterStep(tracker, "steam");
        tracker.ExpectNextStep(step);
        tracker.CompleteOperation(step, success: true);
        var cancellation = new OperationCancellationService(tracker, new ProcessManager(NullLogger<ProcessManager>.Instance),
            OperationConflictTestServices.Owner, NullLogger<OperationCancellationService>.Instance);

        Assert.True(await cancellation.ForceKillAsync(step));

        Assert.True(tracker.HandOffStep(step, RegisterStep(tracker, "epic")),
            "The next step started without the force stop sent to the ended step");
    }

    internal static UnifiedOperationTracker NewTracker() =>
        new(new ProcessManager(NullLogger<ProcessManager>.Instance), NullLogger<UnifiedOperationTracker>.Instance);

    internal static Guid RegisterStep(UnifiedOperationTracker tracker, string service) =>
        tracker.RegisterOperation(OperationType.CorruptionRemoval, $"Corruption Removal ({service})", new CancellationTokenSource());
}
