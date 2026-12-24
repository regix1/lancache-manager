namespace LancacheManager.Core.Services;

/// <summary>
/// One address a prefill container shows up as in the cache log, with the cache service
/// that container downloads from. The live speed hides entries that match both.
/// <paramref name="EndedAtUtc"/> is null while a run is going; after it, only entries that began
/// before it and got no request long after it are the run's own.
/// </summary>
public sealed record PrefillClientAddress(string Service, string ClientIp, DateTime? EndedAtUtc = null);
