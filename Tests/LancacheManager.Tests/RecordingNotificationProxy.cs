using System.Reflection;
using LancacheManager.Core.Interfaces;

namespace LancacheManager.Tests;

/// <summary>
/// Shared <see cref="DispatchProxy"/> that records every interface call it receives (member name plus
/// arguments) so a test can assert which SignalR events were, and were not, broadcast. Return values
/// come from <see cref="NullReturningProxy"/>, so members a test never asserts on stay harmless.
/// <para>
/// Not sealed: <see cref="DispatchProxy.Create{T, TProxy}"/> generates a subtype of the proxy class
/// at runtime.
/// </para>
/// </summary>
internal class RecordingNotificationProxy : NullReturningProxy
{
    public List<(string Method, object?[] Args)> Invocations { get; } = new();

    /// <summary>Runs inside each call, at the moment of the send, so a test can read state that only holds then.</summary>
    public Action<MethodInfo, object?[]>? OnInvoked { get; set; }

    internal List<object?> Sent(string eventName)
        => Invocations
            .Where(call => call.Method == nameof(ISignalRNotificationService.NotifyAllAsync) && (string?)call.Args[0] == eventName)
            .Select(call => call.Args[1])
            .ToList();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is not null)
        {
            Invocations.Add((targetMethod.Name, args ?? Array.Empty<object?>()));
            OnInvoked?.Invoke(targetMethod, args ?? Array.Empty<object?>());
        }

        return base.Invoke(targetMethod, args);
    }
}
