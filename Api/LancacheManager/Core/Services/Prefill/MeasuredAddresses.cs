namespace LancacheManager.Core.Services;

/// <summary>
/// The address-probe hits one marking pass read: every token it read, and the address the cache
/// logged for each run whose stored address differs from it.
/// </summary>
public sealed record MeasuredAddresses(IReadOnlyList<Guid> Tokens, IReadOnlyDictionary<Guid, string> Addresses);
