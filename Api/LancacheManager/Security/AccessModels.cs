using LancacheManager.Models;

namespace LancacheManager.Security;

public sealed record AccessModeState(AccountMode Mode, bool SetupRequired, bool ModeFromEnvironment);

/// <summary>What deleting every account did: how many accounts went, and whether some sessions could not be ended.</summary>
public sealed record AccountWipeResult(int Deleted, bool SessionsKept);
