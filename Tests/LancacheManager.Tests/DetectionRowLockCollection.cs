namespace LancacheManager.Tests;

/// <summary>
/// Test classes that keep the process-wide <c>GameCacheDetectionDataService.DetectionRowWriteLock</c> held while
/// they wait on a signal of their own. A collection with parallelization disabled runs after every parallel
/// collection has finished, one collection at a time, so no other class's bounded wait on that lock can sit
/// behind one of these holds.
/// </summary>
[CollectionDefinition(nameof(DetectionRowLockCollection), DisableParallelization = true)]
public sealed class DetectionRowLockCollection { }
