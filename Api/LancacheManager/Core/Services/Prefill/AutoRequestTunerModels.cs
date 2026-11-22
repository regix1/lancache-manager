namespace LancacheManager.Core.Services;

/// <summary>
/// One active run at a progress reading: what the Auto total is measured from. <paramref name="Tuned"/> is true when the
/// run's request count follows the total.
/// </summary>
internal readonly record struct AutoRunReading(Guid RunId, long Bytes, int AppsDone, bool Ending, bool Tuned);
