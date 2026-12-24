import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount } from './component-hooks.mjs';
import { ofType, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Management > Storage opened while a cache removal runs or waits: the Evicted Items list is read
 * and shown then, not only once that removal has ended.
 */

const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';
const REMOVAL_ACTIVE = 'src/hooks/useCacheRemovalActive.ts';

const EVICTED = { service_name: 'wsus', is_evicted: true, evicted_downloads_count: 3 };

/** The page opened while the server's run list holds `runs`, its list reads held. */
const openDuringRemoval = (runs) => {
  const hub = eventHub();
  const notifications = { runs, notifications: [], addNotification: () => undefined };
  const useNotifications = () => notifications;
  const useCacheRemovalActive = make(
    REMOVAL_ACTIVE,
    'useCacheRemovalActive',
    withStubs(REMOVAL_ACTIVE, { useNotifications, useMemo: (build) => build() })
  );
  assert.equal(useCacheRemovalActive(), true, 'the run counts as a cache removal');
  const errors = { notifyError: () => undefined };
  const t = (key) => key;
  let page;
  const { draw, unmount } = mount(STORAGE, 'StorageSectionContent', {
    useTranslation: () => ({ t }),
    useNotifications,
    useCacheRemovalActive,
    useSignalR: () => hub,
    useErrorHandler: () => errors,
    useConfig: () => ({ config: { dataSources: [] } }),
    useDirectoryPermissionsContext: () => ({}),
    useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
    useCacheScanBlocked: () => ({ blocked: false }),
    useEvictionMode: () => ({
      mode: 'show',
      loading: false,
      error: null,
      requestRef: { current: 0 }
    }),
    useBulkRemoval: () => ({ isEvictedRemovalRunning: false }),
    useSelectionSet: () => ({
      selected: new Set(),
      isSelected: () => false,
      setMany: () => undefined
    }),
    useSectionExpanded: () => [true, () => undefined],
    getNginxReopenGateForEntities: () => ({ available: true, messageKey: null }),
    MANAGEMENT_STORAGE_KEYS: {},
    loadCachedDetectionSnapshot: (...args) => page.held('evicted items')(...args),
    getEvictedGames: (games) => games,
    getEvictedServices: (services) => services,
    ApiService: { getOrphanedDownloads: (...args) => page.held('orphaned downloads')(...args) }
  });
  page = heldPage(() => draw({ isAdmin: true, mockMode: false, gameCacheRefreshKey: 0 }), unmount);
  return page;
};

test('Evicted Items is read and shown while a cache removal runs or waits', async () => {
  const wrong = [];
  for (const type of [
    'game_removal',
    'service_removal',
    'eviction_removal',
    'unmapped_file_removal'
  ]) {
    for (const status of ['queued', 'running', 'canceling']) {
      const page = openDuringRemoval([{ type, status }]);
      await page.settle();
      await page.answer(
        page.reads.filter((read) => read.api === 'evicted items'),
        { games: [], services: [EVICTED] }
      );
      const [{ props: list }] = ofType(page.drawOnce(), 'EvictedItemsList');
      if (list.loading || !list.services.includes(EVICTED))
        wrong.push(`${type} ${status}: ${list.loading ? 'still loading' : 'no evicted item'}`);
      page.unmount();
    }
  }
  assert.deepEqual(wrong, [], 'the list stays away until the removal ends');
});
