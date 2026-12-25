import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { EDGE_HOOK, eventHub, heldPage, hookStore, turns } from './component-hooks.mjs';
import { ofType, withStubs } from './component-tree.mjs';
import { detectorOn, heldTimers } from './removal-managers.mjs';
import { loadApi, make } from './transpile-module.mjs';

/**
 * Management > Storage opened while a cache removal runs or waits: the Evicted Items list is read
 * and shown then, not only once that removal has ended. A scan or a removal that ends while an
 * older read is out is followed by a new read, which Evicted Items and the game list share.
 */

const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';
const REMOVAL_ACTIVE = 'src/hooks/useCacheRemovalActive.ts';
const SNAPSHOT = 'src/components/features/management/game-detection/cacheDetectionData.ts';
const TIMEOUT = 'src/hooks/useTimeoutCallback.ts';

const EVICTED = { service_name: 'wsus', is_evicted: true, evicted_downloads_count: 3 };

/** The shipped removal check over the server's run list `runs`. */
const removalState = (runs) => {
  const notifications = {
    runs,
    notifications: [],
    addNotification: () => undefined,
    updateNotification: () => undefined,
    removeNotification: () => undefined
  };
  const useNotifications = () => notifications;
  const useCacheRemovalActive = make(
    REMOVAL_ACTIVE,
    'useCacheRemovalActive',
    withStubs(REMOVAL_ACTIVE, { useNotifications, useMemo: (build) => build() })
  );
  return { useCacheRemovalActive, useNotifications };
};

/** The Storage page on `hub`; `bindingsOn` gives its removal state and its list reads. */
const mountStorage = (hub, bindingsOn) => {
  const { hooks, draw, unmount } = hookStore();
  const errors = { notifyError: () => undefined };
  const t = (key) => key;
  const Page = make(STORAGE, 'StorageSectionContent', {
    ...withStubs(STORAGE, {}),
    React: { ...React, ...hooks },
    ...hooks,
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', hooks),
    useTranslation: () => ({ t }),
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
    getEvictedGames: (games) => games,
    getEvictedServices: (services) => services,
    ...bindingsOn(hooks)
  });
  return {
    draw: (gameCacheRefreshKey) =>
      draw(() => Page({ isAdmin: true, mockMode: false, gameCacheRefreshKey })),
    unmount
  };
};

/** The page opened while the server's run list holds `runs`, its list reads held. */
const openDuringRemoval = (runs) => {
  const removal = removalState(runs);
  assert.equal(removal.useCacheRemovalActive(), true, 'the run counts as a cache removal');
  let page;
  const { draw, unmount } = mountStorage(eventHub(), () => ({
    ...removal,
    loadCachedDetectionSnapshot: (...args) => page.held('evicted items')(...args),
    ApiService: { getOrphanedDownloads: (...args) => page.held('orphaned downloads')(...args) }
  }));
  page = heldPage(() => draw(0), unmount);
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

/** The shipped shared read of the cached detection, every request of it held. */
const heldDetectionReads = async (t, nonce) => {
  const requests = [];
  t.mock.method(globalThis, 'fetch', (url) => {
    assert.equal(url, '/api/games/detect/cached');
    const request = Promise.withResolvers();
    requests.push(request);
    return request.promise;
  });
  const ApiService = await loadApi(nonce);
  const loadCachedDetectionSnapshot = make(
    SNAPSHOT,
    'loadCachedDetectionSnapshot',
    withStubs(SNAPSHOT, { ApiService })
  );
  return { requests, loadCachedDetectionSnapshot };
};

/**
 * Evicted Items and the game list on one hub and one refresh key, over the shipped shared read.
 * Every request is held in `requests`, and every reload timer in `timers`. The page opened again
 * is given the one that was `left`, whose requests and shared read it goes on with.
 */
const openBothLists = async (t, nonce, left) => {
  const { requests, loadCachedDetectionSnapshot } = left ?? (await heldDetectionReads(t, nonce));
  const hub = eventHub();
  const timers = heldTimers();
  const removal = removalState([]);
  const listBindings = (hooks) => ({
    ...removal,
    useSignalR: () => hub,
    loadCachedDetectionSnapshot,
    ApiService: { getOrphanedDownloads: () => new Promise(() => undefined) },
    CACHED_DETECTION_RELOAD_DELAY_MS: 500,
    useTimeoutCallback: make(TIMEOUT, 'useTimeoutCallback', {
      ...hooks,
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout
    }),
    isSkippedRun: () => false
  });
  const storage = mountStorage(hub, listBindings);
  const store = hookStore();
  // One identity for every draw: the reads must come from the events, not from a new callback.
  const translation = { t: (key) => key };
  const errors = { notifyError: () => undefined };
  const invalidateImages = () => undefined;
  const Detector = detectorOn(store.hooks, {
    ...listBindings(store.hooks),
    useTranslation: () => translation,
    useErrorHandler: () => errors,
    useInvalidateImages: () => invalidateImages,
    buildLoadedResultsSummary: () => null
  });
  let refreshKey = 0;
  // React runs a child's effects before its parent's, so the game list is drawn first.
  const draw = () => ({
    games: store.draw(() => Detector({ isAdmin: true, mockMode: false, refreshKey })),
    page: storage.draw(refreshKey)
  });
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      await turns(1);
      draw();
    }
  };
  draw();
  return {
    requests,
    loadCachedDetectionSnapshot,
    hub,
    timers,
    settle,
    refresh: () => {
      refreshKey += 1;
      draw();
    },
    /** Answers a held request with one cached and one evicted service of these names. */
    answer: async (request, service_name) => {
      request.resolve(
        Response.json({ hasCachedResults: true, games: [], services: [{ service_name }] })
      );
      await settle();
    },
    shown: () => {
      const { games, page } = draw();
      return {
        games: ofType(games, 'ServicesList')[0]?.props.services.map((row) => row.service_name),
        evicted: ofType(page, 'EvictedItemsList')[0]?.props.services.map((row) => row.service_name)
      };
    },
    unmount: () => {
      storage.unmount();
      store.unmount();
    }
  };
};

/** Lets the clock move on, so that the next change is later than every read so far. */
const later = () => new Promise((resolve) => setTimeout(resolve, 5));

for (const [name, change] of [
  ['an eviction scan ends', (lists) => lists.hub.deliver('EvictionScanComplete', {})],
  ['a game scan ends', (lists) => lists.hub.deliver('GameDetectionComplete', {})],
  ['the page is told to refresh', (lists) => lists.refresh()]
])
  for (const olderFirst of [true, false])
    test(`${name} while an older read is out: both lists show the new answer (older ${olderFirst ? 'first' : 'last'})`, async (t) => {
      const lists = await openBothLists(t, `${name} ${olderFirst}`);
      try {
        await lists.settle();
        assert.equal(lists.requests.length, 1, 'the two lists open with one request');

        await later();
        change(lists);
        await later();
        // Each list reads from a timer of its own, one after the other.
        while (lists.timers.fireNext()) await later();
        await lists.settle();
        assert.equal(lists.requests.length, 2, 'the change sends one new request for both lists');

        const [older, newer] = lists.requests;
        if (olderFirst) await lists.answer(older, 'before the change');
        await lists.answer(newer, 'after the change');
        if (!olderFirst) await lists.answer(older, 'before the change');
        assert.deepEqual(lists.shown(), {
          games: ['after the change'],
          evicted: ['after the change']
        });
      } finally {
        lists.unmount();
      }
    });

for (const olderFirst of [true, false])
  test(`Storage left while its read is out and opened again shows the new answer (older ${olderFirst ? 'first' : 'last'})`, async (t) => {
    const left = await openBothLists(t, `reopened ${olderFirst}`);
    await left.settle();
    assert.equal(left.requests.length, 1, 'the two lists open with one request');
    left.unmount();

    // What ends meanwhile reaches no list, so the page opened again cannot know of it.
    await later();
    const lists = await openBothLists(t, '', left);
    try {
      await lists.settle();
      const [older, newer] = lists.requests;
      if (olderFirst) await lists.answer(older, 'before the change');
      if (newer) await lists.answer(newer, 'after the change');
      if (!olderFirst) await lists.answer(older, 'before the change');
      assert.deepEqual(lists.shown(), {
        games: ['after the change'],
        evicted: ['after the change']
      });
      assert.equal(lists.requests.length, 2, 'the two lists open again with one request');
    } finally {
      lists.unmount();
    }
  });
