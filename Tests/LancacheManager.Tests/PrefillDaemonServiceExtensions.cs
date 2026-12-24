using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Tests;

internal static class PrefillDaemonServiceExtensions
{
    /// <summary>
    /// A person's Log in on their own session, for a test that asserts neither the dispatch callback nor the login id.
    /// </summary>
    public static Task<CredentialChallenge?> StartLoginAsync(
        this PrefillDaemonServiceBase daemon,
        string sessionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => daemon.StartPersistentLoginAsync(
            sessionId,
            timeout,
            () => { },
            daemon.GetSession(sessionId)?.UserId ?? Guid.Empty,
            cancellationToken: cancellationToken);
}
