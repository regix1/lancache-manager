namespace LancacheManager.Models;

/// <summary>
/// Whose browsers an event about one session reaches. An account holder's own windows are among the account
/// holders already, so <paramref name="OwnGroup"/> is set only for a session that is not.
/// </summary>
/// <param name="SessionId">The session the event is about.</param>
/// <param name="MainAdminOnly">True when only the main administrator may see the session.</param>
/// <param name="OwnGroup">True when the session's own windows have to be told besides the account holders.</param>
public readonly record struct SessionAudience(
    Guid SessionId,
    bool MainAdminOnly,
    bool OwnGroup);
