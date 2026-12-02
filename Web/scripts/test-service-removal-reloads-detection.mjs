import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * When ServiceRemovalComplete arrives while a cached detection read is in flight, the pruning hook
 * discards the older read. The detector must schedule a follow-up reload for ServiceRemovalComplete
 * just as it does for GameRemovalComplete, EvictionRemovalComplete, and UnmappedFileRemovalComplete.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';

test('ServiceRemovalComplete schedules a cached detection reload', async () => {
  const hub = eventHub();
  const detectionReads = [];
  const loadCachedDetectionSnapshot = () =>
    new Promise((resolve) => {
      detectionReads.push({ resolve });
    });

  const { hooks, draw } = hookStore();
  const GameCacheDetector = make(DETECTOR, 'GameCacheDetector', {
    ...withStubs(DETECTOR, {}),
    React: { ...React, ...hooks },
    ...hooks,
    ApiService: { getCachedGameDetection: loadCachedDetectionSnapshot },
    loadCachedDetectionSnapshot,
    CACHED_DETECTION_RELOAD_DELAY_MS: 10,
    LOADED_RESULTS_SESSION_KEY: 'loaded-results',
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => ({ on: hub.on, off: hub.off, isConnected: true }),
    useAuth: () => ({ isAdmin: true, authMode: 'authenticated' }),
    useMockMode: () => ({ mockMode: false }),
    useNotifications: () => ({
      notifications: [],
      addNotification: () => 'n1',
      updateNotification: () => undefined,
      removeNotification: () => undefined
    }),
    useSetupStatus: () => ({
      setupStatus: { hasProcessedLogs: true },
      isSetupStatusKnown: true,
      isLoading: false,
      refreshSetupStatus: () => undefined
    }),
    useDirectoryPermissionsContext: () => ({
      cacheReadOnly: false,
      logsReadOnly: false,
      cacheExist: true,
      logsExist: true,
      checkingPermissions: false
    }),
    useInvalidateImages: () => () => undefined,
    useSectionExpanded: () => [true, () => undefined],
    useBulkRemoval: () => ({
      runCacheRemoval: async () => undefined,
      cancelCacheRemoval: async () => undefined,
      bulkRemovalState: null
    }),
    useSelectionSet: () => ({
      isSelected: () => false,
      toggle: () => undefined,
      clear: () => undefined,
      selectAll: () => undefined,
      selected: new Set(),
      selectedIds: new Set(),
      count: 0
    }),
    useCacheScanBlocked: () => ({ blocked: false, reason: null }),
    useTimeoutCallback: (delayMs) => (fn) => setTimeout(fn, delayMs),
    useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
    isCardDiskActionBlocked: () => false,
    getNginxReopenGateForEntities: () => ({ blocked: false }),
    useSteamWebApiStatus: () => ({ status: { isFullyOperational: true } }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useConfig: () => ({ config: { dataSources: [] } }),
    useFormattedDateTime: () => '',
    useReconnectRefetch: () => undefined,
    useScheduledRemovalRefresh: (fn) => fn,
    useCompletedRemovalPruning: ({ dropOlderReads }) => {
      hooks.useEffect(() => {
        const onServiceRemoved = () => {
          dropOlderReads();
        };
        hub.on('ServiceRemovalComplete', onServiceRemoved);
        return () => hub.off('ServiceRemovalComplete', onServiceRemoved);
      }, [dropOlderReads]);
    },
    sessionStore: { getItem: () => null, setItem: () => undefined, removeItem: () => undefined },
    getActiveGames: (items) => items,
    getActiveServices: (items) => items,
    getErrorMessage: (err) => String(err),
    isSkippedRun: () => false,
    failedResetIncludes: () => false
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
