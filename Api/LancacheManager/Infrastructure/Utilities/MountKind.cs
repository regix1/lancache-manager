namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Identifies which host mount a bounded check is reading, so a stall reports the matching folder and stage key.
/// </summary>
public enum MountKind
{
    Logs,
    Cache
}
