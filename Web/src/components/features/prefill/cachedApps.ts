export function resolveCachedAppIds(
  previous: readonly string[],
  verified: readonly string[],
  unknown: readonly string[]
): string[] {
  const unresolved = new Set(unknown);
  return [...new Set([...verified, ...previous.filter((id) => unresolved.has(id))])];
}

type ResolvedCacheStatus = 'cached' | 'outdated' | 'unknown' | 'notCached';

export function resolveCacheStatus(
  appId: string,
  cached: ReadonlySet<string>,
  outdated: ReadonlySet<string>,
  unknown: ReadonlySet<string>
): ResolvedCacheStatus {
  const key = appId.toLowerCase();
  if (unknown.has(key)) return 'unknown';
  if (outdated.has(key)) return 'outdated';
  if (cached.has(key)) return 'cached';
  return 'notCached';
}

/** The cached apps that need no download: one with an update or an unknown state is left out. */
export function currentCachedAppIds(
  cached: readonly string[],
  outdated: readonly string[],
  unknown: readonly string[]
): string[] {
  const cachedKeys = new Set(cached.map((id) => id.toLowerCase()));
  const outdatedKeys = new Set(outdated.map((id) => id.toLowerCase()));
  const unknownKeys = new Set(unknown.map((id) => id.toLowerCase()));
  return cached.filter(
    (id) => resolveCacheStatus(id, cachedKeys, outdatedKeys, unknownKeys) === 'cached'
  );
}
