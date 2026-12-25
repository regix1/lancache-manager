using System.Reflection;
using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services;

namespace LancacheManager.Tests;

internal static class DaemonTestMethods
{
    internal static async Task InvokePrivateHandlerAsync(
        PrefillDaemonServiceBase daemon,
        string methodName,
        params object?[] args)
    {
        var method = typeof(PrefillDaemonServiceBase).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                $"{methodName} not found on {nameof(PrefillDaemonServiceBase)}");
        // Reflection binds no optional parameter, so each one the caller leaves out gets its declared default.
        await (Task)method.Invoke(daemon,
            [.. args, .. method.GetParameters().Skip(args.Length).Select(parameter => parameter.DefaultValue)])!;
    }

    /// <summary>
    /// Hands each status push of the session's client to the session, as
    /// PrefillDaemonServiceBase.ConnectAndRegisterSessionAsync does for a live one.
    /// </summary>
    internal static void ApplyStatusPushes(PrefillDaemonServiceBase daemon, DaemonSession session)
        => session.Client.OnStatusUpdate += status =>
            InvokePrivateHandlerAsync(daemon, "ApplyStatusAsync", session, status, null);

    /// <summary>Pushes the daemon's status for a refused sign-in to the session.</summary>
    internal static Task PushRefusalAsync(PrefillDaemonServiceBase daemon, DaemonSession session)
        => InvokePrivateHandlerAsync(
            daemon,
            "ApplyStatusAsync",
            session,
            new DaemonStatus { Status = "awaiting-login", ErrorCode = "login-failed", Message = "Login failed: Credentials rejected." },
            null);

    internal static DaemonStatus AccountRefusedPush()
        => new() { Status = "auth-required", Message = "Authentication is required" };

    internal static Task<CredentialChallenge?> StartSavedLoginAsync(
        PrefillDaemonServiceBase daemon, DaemonSession session, CancellationToken cancellationToken = default)
        => daemon.ReusePersistentIntegrationLoginAsync(
            session.Id, null, () => { }, Guid.NewGuid(),
            new IntegrationLease(daemon, 0, null, () => { }, () => { }),
            Guid.NewGuid(),
            cancellationToken);

    /// <summary>A Unix socket client that reaches no daemon.</summary>
    internal static SocketDaemonClient NewSocketClient() =>
        new("/nonexistent.sock", "secret", null) { SignInLostStageKey = "errors.steam.signInLost" };

    /// <summary>A TCP client that reaches no daemon: a daemon listens on 45555, not on this port.</summary>
    internal static TcpDaemonClient NewTcpClient() =>
        new("127.0.0.1", 45556, "secret", null) { SignInLostStageKey = "errors.steam.signInLost" };
}
