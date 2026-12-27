using LancacheManager.Core.Services;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Hubs;

/// <summary>
/// The answer to a guest's create: the new session, or the translation key and values of the refusal.
/// </summary>
public sealed class CreateSessionResult
{
    public DaemonSessionDto? Session { get; init; }
    public string? StageKey { get; init; }
    public Dictionary<string, object?>? Context { get; init; }
}

/// <summary>
/// The caller's running start and active session on this service.
/// </summary>
public sealed class SessionStartResponse
{
    public SessionStartStep? Step { get; init; }
    public long? DownloadedBytes { get; init; }
    public DaemonSessionDto? Session { get; init; }
}
