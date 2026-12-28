namespace LancacheManager.Core.Interfaces;

/// <summary>
/// Ends a pending integration sign-in started by a session that has ended, without touching saved logins.
/// </summary>
public interface ISessionLoginCanceler
{
    void CancelLoginOfSession(Guid sessionId);
}
