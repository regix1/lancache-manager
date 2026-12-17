using System.Reflection;
using LancacheManager.Controllers;
using LancacheManager.Core.Interfaces;
using LancacheManager.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace LancacheManager.Tests;

/// <summary>
/// The event reads forward the request token, so a browser that goes away stops them at the event
/// store.
/// </summary>
public sealed class EventsControllerCancelTests
{
    [Fact]
    public async Task ACanceledActiveEventReadStopsAtTheEventStoreAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Events().GetActiveAsync(canceled.Token));
    }

    [Fact]
    public async Task ACanceledCalendarReadStopsAtTheEventStoreAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Events().GetCalendarEventsAsync(0, 86_400, canceled.Token));
    }

    // The event lookup that comes first answers whatever token it gets, so only the download read
    // can end the request.
    [Fact]
    public async Task ACanceledEventDownloadReadStopsAtTheEventStoreAsync()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Events().GetDownloadsAsync(7, canceled.Token));
    }

    private static EventsController Events() => new(
        DispatchProxy.Create<IEventsService, TokenHonoringEventsProxy>(),
        DispatchProxy.Create<ISignalRNotificationService, NullReturningProxy>(),
        NullLogger<EventsController>.Instance);

    /// <summary>
    /// Answers the event lookup with an event whatever its token, and every other read with a
    /// canceled task only when the token it was handed is canceled.
    /// </summary>
    internal class TokenHonoringEventsProxy : NullReturningProxy
    {
        private static readonly MethodInfo FromCanceled = typeof(Task)
            .GetMethods()
            .Single(method => method.Name == nameof(Task.FromCanceled) && method.IsGenericMethodDefinition);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IEventsService.GetByIdAsync))
                return Task.FromResult<Event?>(new Event { Id = (long)args![0]!, Name = "event" });

            if (targetMethod is not null
                && args?.OfType<CancellationToken>().FirstOrDefault() is { IsCancellationRequested: true } token
                && targetMethod.ReturnType.IsGenericType)
            {
                return FromCanceled
                    .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0])
                    .Invoke(null, [token]);
            }

            return base.Invoke(targetMethod, args);
        }
    }
}
