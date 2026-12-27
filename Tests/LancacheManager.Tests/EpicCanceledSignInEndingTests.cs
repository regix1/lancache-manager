using System.Reflection;
using LancacheManager.Middleware;
using LancacheManager.Models;

namespace LancacheManager.Tests;

/// <summary>
/// A canceled Epic sign-in records the cancel key instead of the expired-window key, while a sign-in
/// whose window actually ended keeps the expired-window key.
/// </summary>
public sealed class EpicCanceledSignInEndingTests
{
    [Fact]
    public async Task CancelDuringCodeExchangeRecordsSignInCanceledKeyAsync()
    {
        using EpicSignInMappingTests.Rig rig = new();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler.Before = (request, cancellationToken) =>
        {
            if (request.Method != HttpMethod.Post) return Task.CompletedTask;
            reached.TrySetResult();
            // TaskCompletionSource.Task takes no token
            return gate.Task.WaitAsync(cancellationToken);
        };
        EpicLoginUrlResponse start = await rig.BeginAsync();
        Task submit = rig.SubmitAsync(start.AttemptId);
        // TaskCompletionSource.Task takes no token
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(await rig.Service.CancelRefreshAsync(rig.Fixture.Owner, start.AttemptId));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit.WaitAsync(TimeSpan.FromSeconds(10)));
        IntegrationLoginEnding? ending = rig.Service.GetAuthStatus(rig.Fixture.Owner, start.AttemptId).LoginEnding;
        Assert.NotNull(ending);
        Assert.Equal(OperationStatus.Canceled, ending.Status);
        Assert.Equal("errors.integration.signInCanceled", ending.StageKey);
    }

    [Fact]
    public async Task CancelWhileWaitingForRefreshFlagRecordsSignInCanceledKeyAsync()
    {
        using EpicSignInMappingTests.Rig rig = new();
        EpicLoginUrlResponse start = await rig.BeginAsync();
        FieldInfo flag = typeof(LancacheManager.Core.Services.EpicMapping.EpicMappingService)
            .GetField("_isProcessingInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        flag.SetValue(rig.Service, 1);
        try
        {
            Task submit = rig.SubmitAsync(start.AttemptId);
            Assert.False(submit.IsCompleted);
            Assert.True(await rig.Service.CancelRefreshAsync(rig.Fixture.Owner, start.AttemptId));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => submit.WaitAsync(TimeSpan.FromSeconds(10)));
            IntegrationLoginEnding? ending = rig.Service.GetAuthStatus(rig.Fixture.Owner, start.AttemptId).LoginEnding;
            Assert.NotNull(ending);
            Assert.Equal(OperationStatus.Canceled, ending.Status);
            Assert.Equal("errors.integration.signInCanceled", ending.StageKey);
        }
        finally
        {
            flag.SetValue(rig.Service, 0);
        }
    }

    [Fact]
    public async Task WindowEndWhileWaitingForRefreshFlagKeepsAttemptExpiredKeyAsync()
    {
        using EpicSignInMappingTests.Rig rig = new();
        rig.Fixture.Epic.IntegrationLoginWindow = TimeSpan.FromSeconds(2);
        EpicLoginUrlResponse start = await rig.BeginAsync();
        FieldInfo flag = typeof(LancacheManager.Core.Services.EpicMapping.EpicMappingService)
            .GetField("_isProcessingInt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        flag.SetValue(rig.Service, 1);
        try
        {
            Task submit = rig.SubmitAsync(start.AttemptId);
            ConflictException refused = await Assert.ThrowsAsync<ConflictException>(
                () => submit.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("errors.integration.attemptExpired", refused.StageKey);

            IntegrationLoginEnding? ending = rig.Service.GetAuthStatus(rig.Fixture.Owner, start.AttemptId).LoginEnding;
            Assert.NotNull(ending);
            Assert.Equal(OperationStatus.Failed, ending.Status);
            Assert.Equal("errors.integration.attemptExpired", ending.StageKey);
        }
        finally
        {
            flag.SetValue(rig.Service, 0);
        }
    }
}
