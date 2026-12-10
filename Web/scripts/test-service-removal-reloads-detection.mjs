import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { detectorOn } from './removal-managers.mjs';

/**
 * When ServiceRemovalComplete arrives while a cached detection read is in flight, the pruning hook
 * discards the older read. The detector must schedule a follow-up reload for ServiceRemovalComplete
 * just as it does for GameRemovalComplete, EvictionRemovalComplete, and UnmappedFileRemovalComplete.
 */

test('ServiceRemovalComplete schedules a cached detection reload', async () => {
  const hub = eventHub();
  const detectionReads = [];
  const loadCachedDetectionSnapshot = () =>
    new Promise((resolve) => {
      detectionReads.push({ resolve });
    });

  const { hooks, draw } = hookStore();
  const GameCacheDetector = detectorOn(hooks, {
    ApiService: { getCachedGameDetection: loadCachedDetectionSnapshot },
    loadCachedDetectionSnapshot,
    useSignalR: () => ({ on: hub.on, off: hub.off, isConnected: true }),
    useNotifications: () => ({
      notifications: [],
      addNotification: () => 'n1',
      updateNotification: () => undefined,
      removeNotification: () => undefined
    }),
    useTimeoutCallback: (delayMs) => (fn) => setTimeout(fn, delayMs),
    useCompletedRemovalPruning: ({ dropOlderReads }) => {
      hooks.useEffect(() => {
        const onServiceRemoved = () => {
          dropOlderReads();
        };
        hub.on('ServiceRemovalComplete', onServiceRemoved);
        return () => hub.off('ServiceRemovalComplete', onServiceRemoved);
      }, [dropOlderReads]);
    }
  });

  const render = () => draw(() => GameCacheDetector({ isAdmin: true, mockMode: false }));
  render();
  await turn();
  const initialCount = detectionReads.length;
  assert.ok(initialCount >= 1, 'expected initial cached detection read on mount');

  // ServiceRemovalComplete arrives while the initial read is still in flight.
  hub.deliver('ServiceRemovalComplete', { serviceName: 'steam', success: true });
  await turn();
  render();
  await turn();

  // Resolve the superseded initial read.
  while (detectionReads.length > 0 && detectionReads.length <= initialCount) {
    detectionReads.shift().resolve({
      hasCachedResults: true,
      games: [],
      services: [{ service_name: 'steam', cache_files_found: 1, total_size_bytes: 100 }]
    });
    await turn();
  }
  // Allow any scheduled reload (e.g., setTimeout/debounce) to fire.
  await new Promise((resolve) => setTimeout(resolve, 600));
  await turn();
  render();
  await turn();

  assert.ok(
    detectionReads.length >= 1,
    'expected a follow-up cached detection reload after ServiceRemovalComplete'
  );
});
