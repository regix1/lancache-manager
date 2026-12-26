import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, featureTree, ofType } from './component-tree.mjs';
import {
  englishI18n,
  loadNotificationModules,
  make,
  operationBusyFor,
  operationRunRow,
  ordersOf,
  pushRun,
  translator
} from './transpile-module.mjs';

/**
 * The Disk Cache Management card, drawn as it ships on a hook store with the shipped cache size
 * provider drawn on the same store, so the card reads the provider's own state after every answer.
 *
 *   - A clear of one datasource keeps the saved Cache Size scan on the server. When the clear ends,
 *     the card keeps showing the last figure while it reloads it; it never falls back to the
 *     "click Scan to calculate" empty state or the calculating spinner for a figure it already has.
 *   - The card asks the server whether rsync is installed. When that request fails, the card tells
 *     the user so, instead of drawing exactly what it draws when rsync is not installed.
 *   - The disk that shows the running clear comes from the clear's own run, so a reload, another
 *     window and a confirmation dialog that was closed again change nothing about it.
 *   - The saved scan is read with a read-only cache folder too, and that read starts no scan.
 */

const CARD = 'src/components/features/management/cache/CacheManager.tsx';
const SIZE_STATE = 'src/contexts/CacheSizeContext.tsx';
const translate = translator('en');
const storeModules = await loadNotificationModules(englishI18n);

/** A saved Cache Size scan, as GET /api/cache/size returns it. */
const savedScan = {
  totalBytes: 4096,
  totalFiles: 18,
  totalDirectories: 3,
  hexDirectories: 2,
  scanDurationMs: 40,
  formattedSize: '4 KB',
  timestamp: '2026-11-19T12:00:00Z',
  isCached: true,
  estimatedDeletionTimes: {
    preserveSeconds: 1,
    fullSeconds: 1,
    rsyncSeconds: 1,
    preserveFormatted: '1s',
    fullFormatted: '1s',
    rsyncFormatted: '1s'
  }
};

const typeName = (element) =>
  typeof element.type === 'string' ? element.type : element.type?.name || 'anonymous';

/** What the card's Cache Size panel shows: the figure, the empty state or the spinner line. */
const sizePanel = (tree) => {
  const elements = elementsIn(tree);
  if (elements.some((element) => element.props.className === 'mgmt-stat-grid')) return 'the figure';
  if (
    elements.some(
      (element) =>
        typeName(element) === 'EmptyState' &&
        element.props.title === translate('management.cache.clickScanToCalculate')
    )
  )
    return 'the "click Scan to calculate" empty state';
  if (
    elements.some(
      (element) =>
        element.type === 'span' &&
        element.props.children === translate('management.cache.calculatingSize')
    )
  )
    return 'the calculating spinner';
  return 'nothing';
};

/** A drawn tree as text: element types and every prop that is not a function. */
const shapeOf = (node) =>
  JSON.stringify(node, (key, value) => {
    if (typeof value === 'function') return undefined;
    if (React.isValidElement(value)) return { type: typeName(value), props: value.props };
    if (key === '_owner' || key === '_store') return undefined;
    return value;
  });

/** What the run list hands the card and the provider: the live runs and the runs whose repair runs. */
const notificationsOf = (runList) => () => ({
  notifications: [...runList.runs, ...runList.repairingRuns],
  runs: runList.runs,
  repairingRuns: runList.repairingRuns,
  isAnyRemovalRunning: false
});

/**
 * The shipped card with the shipped cache size provider, both on one hook store. `api` answers the
 * card's and the provider's requests; `onError` is the card's error prop. `mode.mockMode` is read on
 * every draw, so a case turns demo mode on and off by setting it. `runList` is what the run list holds.
 */
const mountCard = async (api, onError, mode = { mockMode: false }, cacheReadOnly = false) => {
  const handlers = new Map();
  const signalR = {
    on: (name, handler) => handlers.set(name, [...(handlers.get(name) ?? []), handler]),
    off: (name, handler) =>
      handlers.set(
        name,
        (handlers.get(name) ?? []).filter((registered) => registered !== handler)
      ),
    isConnected: true
  };
  const { hooks, draw } = hookStore();
  const ReactWithHooks = { ...React, ...hooks };
  // The shipped repair-end hook reads this run list: a clear's row turns repairing as its Complete
  // event arrives, and leaves the list when its repair ends.
  const runList = { runs: [], repairingRuns: [] };
  const useNotifications = notificationsOf(runList);
  const { useRepairEnd } = shippedWaits(hooks, useNotifications);
  const SizeState = make(SIZE_STATE, 'CacheSizeProvider', {
    React: ReactWithHooks,
    ...hooks,
    i18n: { t: translate },
    ApiService: api,
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError',
    isRefusal: () => false,
    useSignalR: () => signalR,
    useAuth: () => ({ isAdmin: true }),
    useReconnectRefetch: () => undefined,
    useRepairEnd,
    useNotifications,
    CacheSizeContext: { Provider: 'cache-size-provider' }
  });
  let cacheSizeState = null;
  const config = {
    cacheDeleteMode: 'preserve',
    dataSources: [
      { name: 'alpha', cachePath: '/cache/alpha', enabled: true, cacheWritable: true },
      { name: 'beta', cachePath: '/cache/beta', enabled: true, cacheWritable: true }
    ]
  };
  const { Root: Card, draw: drawFeatures } = await featureTree(CARD, 'CacheManager', {
    React: ReactWithHooks,
    ...hooks,
    useTranslation: () => ({ t: translate }),
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    isTimeoutError: () => false,
    ApiService: api,
    useSignalR: () => signalR,
    useConfig: () => ({
      config,
      updateConfig: () => undefined,
      refreshConfig: async () => undefined
    }),
    useCacheSize: () => cacheSizeState,
    useStats: () => ({
      cacheInfo: { hasCacheScan: true, scanStale: true },
      refreshStats: async () => undefined
    }),
    useNotifications,
    useRepairEnd,
    useOperationBusy: (options) => operationBusyFor(options, runList.runs),
    useSelectionSet: () => ({ selected: new Set(['alpha']), toggle: () => undefined }),
    useDirectoryPermissionsContext: () => ({
      cacheReadOnly,
      logsReadOnly: false,
      cacheExist: true,
      logsExist: true,
      checkingPermissions: false
    }),
    useCacheScanBlocked: () => ({ available: true, blocked: false, tooltip: undefined }),
    useReconnectRefetch: () => undefined,
    useSectionExpanded: () => [true, () => undefined],
    useAccordionGroupItem: () => undefined,
    isCardDiskActionBlocked: () => false,
    formatBytes: (bytes) => `${bytes} B`,
    formatCount: (count) => String(count),
    formatRelativeTime: () => 'earlier'
  });
  const drawCard = () =>
    draw(() => {
      cacheSizeState = SizeState({ children: null }).props.value;
      return drawFeatures(
        Card({ isAdmin: true, authMode: 'authenticated', mockMode: mode.mockMode, onError })
      );
    });
  const settle = async (seen = []) => {
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      seen.push(drawCard());
    }
    return seen;
  };
  const fire = (name, message) => {
    if (name === 'CacheClearingComplete')
      runList.repairingRuns = [clearRun(message.operationId, 'completed', true)];
    (handlers.get(name) ?? []).forEach((handler) => handler(message));
  };
  // The page draws the repairing row, then the repair ends; the next draw sees it gone. The frame
  // drawn while the repair ran is returned, so a case reads what the card showed during the repair.
  const endClearRepair = () => {
    const repairing = drawCard();
    runList.repairingRuns = [];
    return repairing;
  };
  return { drawCard, settle, fire, endClearRepair, config, runList };
};

test('a one-datasource clear keeps the cache size figure on the card while it reloads', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const api = {
      getCacheSize: async () => ({ ...savedScan }),
      isRsyncAvailable: async () => ({ available: false }),
      clearDatasourceCache: async () => ({ operationId: 'clear-alpha' }),
      clearAllCache: async () => ({ operationId: 'clear-all' }),
      setCacheDeleteMode: async (deleteMode) => ({ deleteMode })
    };
    const card = await mountCard(api, () => undefined);
    card.drawCard();
    const mounted = await card.settle();
    assert.equal(
      sizePanel(mounted.at(-1)),
      'the figure',
      'before the clear the card did not show the saved scan, so this case proves nothing'
    );

    // The user opens alpha, clicks its Clear button and confirms.
    const clearButton = elementsIn(mounted.at(-1)).find(
      (element) =>
        typeName(element) === 'Button' &&
        element.props.color === 'destructive' &&
        element.props.children === translate('management.cache.clearCache')
    );
    assert.ok(clearButton, 'the card drew no Clear button for a datasource');
    clearButton.props.onClick({ stopPropagation: () => undefined });
    const confirming = await card.settle();
    const [dialog] = ofType(confirming.at(-1), 'ConfirmationModal');
    assert.equal(dialog?.props.opened, true, 'the Clear button did not open the confirm dialog');
    await dialog.props.onConfirm();
    await card.settle();

    // The clear of alpha ends; the server still holds the same scan, now marked outdated.
    card.fire('CacheClearingComplete', {
      operationId: 'clear-alpha',
      success: true,
      canceled: false,
      status: 'completed',
      stageKey: 'signalr.cacheClear.cleared',
      message: 'signalr.cacheClear.cleared',
      filesDeleted: 9
    });
    // Its repair runs, then ends after the Complete event.
    const shown = [card.endClearRepair(), card.drawCard()];
    await card.settle(shown);

    const panels = [...new Set(shown.map(sizePanel))];
    assert.deepEqual(
      panels,
      ['the figure'],
      `after a clear of one datasource the Cache Size panel showed ${panels.join(', then ')}, ` +
        'instead of keeping the last scan figure while it reloads'
    );
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('demo mode hides the size of the real cache and its read error, and turning it off shows them again', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const answers = [
      async () => ({ ...savedScan }),
      async () => {
        throw new Error('The cache folder could not be read.');
      }
    ];
    for (const [index, getCacheSize] of answers.entries()) {
      let reads = 0;
      const mode = { mockMode: false };
      const card = await mountCard(
        {
          getCacheSize: () => {
            reads += 1;
            return getCacheSize();
          },
          isRsyncAvailable: async () => ({ available: false })
        },
        () => undefined,
        mode
      );
      card.drawCard();
      const real = (await card.settle()).at(-1);
      const showsReal = (tree) =>
        index === 0
          ? sizePanel(tree) === 'the figure'
          : shapeOf(tree).includes('The cache folder could not be read.');
      assert.equal(showsReal(real), true, 'the card did not show the real answer to begin with');
      const readsBefore = reads;

      mode.mockMode = true;
      const demo = await card.settle();
      assert.equal(demo.some(showsReal), false, 'demo mode kept what the real cache answered');

      mode.mockMode = false;
      assert.equal(showsReal((await card.settle()).at(-1)), true, 'the real answer did not return');
      assert.equal(reads, readsBefore, 'the switch asked the server again');
    }
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('a failed rsync check tells the user instead of hiding the rsync option silently', async () => {
  const shippedDocument = globalThis.document;
  const shippedConsoleError = console.error;
  globalThis.document = tabDocument().page;
  // The card logs the failed request; the log is not what the user reads.
  console.error = () => undefined;
  try {
    const drawnWith = async (isRsyncAvailable) => {
      const errors = [];
      const card = await mountCard(
        {
          getCacheSize: async () => ({ available: false }),
          isRsyncAvailable,
          clearDatasourceCache: async () => ({}),
          clearAllCache: async () => ({}),
          setCacheDeleteMode: async (deleteMode) => ({ deleteMode })
        },
        (message) => errors.push(message)
      );
      card.drawCard();
      const drawn = await card.settle();
      return { shape: shapeOf(drawn.at(-1)), errors };
    };

    const notInstalled = await drawnWith(async () => ({ available: false }));
    const failed = await drawnWith(async () => {
      throw new Error('Failed to fetch');
    });

    assert.ok(
      failed.errors.length > 0 || failed.shape !== notInstalled.shape,
      'when the rsync check request failed the card drew exactly what it draws when rsync is not ' +
        'installed and reported no error, so the user is never told the check failed'
    );
  } finally {
    globalThis.document = shippedDocument;
    console.error = shippedConsoleError;
  }
});

/**
 * The shipped repair-end and reconnect hooks, compiled on one hook store and reading `useNotifications`,
 * so a repair ends for the card and the provider exactly when the run list the test sets says so.
 */
const shippedWaits = (hooks, useNotifications) => {
  const useReconnectRefetch = make('src/hooks/useReconnectRefetch.ts', 'useReconnectRefetch', {
    useEffect: hooks.useEffect,
    useRef: hooks.useRef
  });
  const useRepairEnd = make('src/hooks/useRepairEnd.ts', 'useRepairEnd', {
    useNotifications,
    useReconnectRefetch
  });
  return { useReconnectRefetch, useRepairEnd };
};

/** A clear's run as the run list shows it: live while it runs, then ended with its repair running. */
const clearRun = (operationId, status, repairing) => ({
  id: operationId,
  type: 'cache_clearing',
  status,
  repairing,
  message: '',
  startedAt: new Date(0),
  details: { operationId }
});

const PAGE_EMPTY = 'the "click Scan to calculate" empty state';
const RUN_END = 'the run end';
const REPAIR_END = 'the repair end';

/**
 * The app around the card: the cache size provider stays mounted for the whole app on its own hook
 * store, while the card is drawn on a store of its own, so the person can leave Management (the card
 * unmounts) and come back (a new card mounts). The tab's document can go to the background and come
 * back. `server.scan` is the saved Cache Size scan GET /api/cache/size answers with, null once deleted.
 * `server.deletesScanAt` says which end of the Clear all deletes it: the run end, before the Complete
 * event, or the repair end, when the run's outcome save had not landed by its Complete event.
 */
const openManagement = async (server, isRsyncAvailable, connected) => {
  const handlers = new Map();
  const signalR = {
    on: (name, handler) => handlers.set(name, [...(handlers.get(name) ?? []), handler]),
    off: (name, handler) =>
      handlers.set(
        name,
        (handlers.get(name) ?? []).filter((registered) => registered !== handler)
      ),
    isConnected: connected
  };
  const runList = { runs: [], repairingRuns: [] };
  const useNotifications = notificationsOf(runList);
  const api = {
    getCacheSize: async () => (server.scan === null ? { available: false } : { ...server.scan }),
    isRsyncAvailable,
    clearDatasourceCache: async () => ({ operationId: 'clear-alpha' }),
    clearAllCache: async () => {
      // The server's run row opens the card.
      runList.runs = [clearRun('clear-all', 'running', false)];
      return { operationId: 'clear-all' };
    },
    setCacheDeleteMode: async (deleteMode) => ({ deleteMode })
  };
  const sizeStore = hookStore();
  const { Root: SizeState } = await featureTree(SIZE_STATE, 'CacheSizeProvider', {
    React: { ...React, ...sizeStore.hooks },
    ...sizeStore.hooks,
    ...shippedWaits(sizeStore.hooks, useNotifications),
    i18n: { t: translate },
    ApiService: api,
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError',
    isRefusal: () => false,
    useSignalR: () => signalR,
    useAuth: () => ({ isAdmin: true }),
    useNotifications,
    CacheSizeContext: { Provider: 'cache-size-provider' }
  });
  const config = {
    cacheDeleteMode: 'preserve',
    dataSources: [
      { name: 'alpha', cachePath: '/cache/alpha', enabled: true, cacheWritable: true },
      { name: 'beta', cachePath: '/cache/beta', enabled: true, cacheWritable: true }
    ]
  };
  let cacheSizeState = null;
  let card = null;
  const openCard = async () => {
    const store = hookStore();
    const { Root, draw } = await featureTree(CARD, 'CacheManager', {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      ...shippedWaits(store.hooks, useNotifications),
      useTranslation: () => ({ t: translate }),
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message,
      isTimeoutError: () => false,
      ApiService: api,
      useSignalR: () => signalR,
      useConfig: () => ({
        config,
        updateConfig: () => undefined,
        refreshConfig: async () => undefined
      }),
      useCacheSize: () => cacheSizeState,
      useStats: () => ({
        cacheInfo: { hasCacheScan: server.scan !== null, scanStale: false },
        refreshStats: async () => undefined
      }),
      useNotifications,
      useOperationBusy: () => false,
      useSelectionSet: () => ({ selected: new Set(), toggle: () => undefined }),
      useDirectoryPermissionsContext: () => ({
        cacheReadOnly: false,
        logsReadOnly: false,
        cacheExist: true,
        logsExist: true,
        checkingPermissions: false
      }),
      useCacheScanBlocked: () => ({ available: true, blocked: false, tooltip: undefined }),
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      isCardDiskActionBlocked: () => false,
      formatBytes: (bytes) => `${bytes} B`,
      formatCount: (count) => String(count),
      formatRelativeTime: () => 'earlier'
    });
    card = { store, Root, draw };
  };
  const drawApp = () => {
    sizeStore.draw(() => {
      cacheSizeState = SizeState({ children: null }).props.value;
    });
    if (card === null) return null;
    const { store, Root, draw } = card;
    return store.draw(() =>
      draw(
        Root({
          isAdmin: true,
          authMode: 'authenticated',
          mockMode: false,
          onError: () => undefined
        })
      )
    );
  };
  const settle = async () => {
    let drawn = drawApp();
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      drawn = drawApp();
    }
    return drawn;
  };
  const leaveCard = () => {
    card.store.unmount();
    card = null;
  };
  const fire = (name, message) => (handlers.get(name) ?? []).forEach((handler) => handler(message));
  /** The finished Clear all: its run end may delete the saved scan, then its Complete event arrives. */
  const clearAllEnds = () => {
    if (server.deletesScanAt === RUN_END) server.scan = null;
    runList.runs = [];
    runList.repairingRuns = [clearRun('clear-all', 'completed', true)];
    fire('CacheClearingComplete', {
      operationId: 'clear-all',
      success: true,
      canceled: false,
      status: 'completed',
      stageKey: 'signalr.cacheClear.cleared',
      message: 'signalr.cacheClear.cleared',
      filesDeleted: 18
    });
  };
  const repairEnds = () => {
    if (server.deletesScanAt === REPAIR_END) server.scan = null;
    runList.repairingRuns = [];
  };
  return { signalR, openCard, leaveCard, drawApp, settle, clearAllEnds, repairEnds };
};

/** A document the test can send to the background and bring back, as the browser does with a tab. */
const tabDocument = () => {
  const page = Object.assign(new EventTarget(), { hidden: false, visibilityState: 'visible' });
  const show = (visible) => {
    page.hidden = !visible;
    page.visibilityState = visible ? 'visible' : 'hidden';
    page.dispatchEvent(new Event('visibilitychange'));
  };
  return { page, show };
};

/**
 * Management open on the saved scan, with a Clear all the person clicked and confirmed now running;
 * `deletesScanAt` is the end of the Clear all at which the server deletes the scan.
 */
const clearAllRunning = async (deletesScanAt = RUN_END) => {
  const server = { scan: { ...savedScan }, deletesScanAt };
  const app = await openManagement(server, async () => ({ available: false }), true);
  await app.openCard();
  const opened = await app.settle();
  assert.equal(
    sizePanel(opened),
    'the figure',
    'before the clear the card did not show the saved scan, so this case proves nothing'
  );
  const menu = elementsIn(opened).find((element) => typeName(element) === 'SectionActionsMenu');
  const clearAll = elementsIn(menu?.props.children(() => undefined)).find(
    (element) => typeName(element) === 'ActionMenuDangerItem'
  );
  assert.ok(clearAll, 'the card drew no Clear all item in its actions menu');
  clearAll.props.onClick();
  const confirming = await app.settle();
  const [dialog] = ofType(confirming, 'ConfirmationModal');
  assert.equal(dialog?.props.opened, true, 'Clear all did not open the confirm dialog');
  await dialog.props.onConfirm();
  await app.settle();
  return app;
};

/**
 * Runs the steps in every order `allowed` keeps, each on a fresh Management page with a Clear all
 * running, once with the server deleting the scan at the run end and once at the repair end, and
 * returns each order after which the card did not show the cleared cache.
 */
const ordersShowingTheOldFigure = async (steps, allowed) => {
  const wrong = [];
  for (const deletesScanAt of [RUN_END, REPAIR_END]) {
    for (const order of ordersOf(Object.keys(steps)).filter(allowed)) {
      const app = await clearAllRunning(deletesScanAt);
      for (const step of order) {
        await steps[step](app);
        await app.settle();
      }
      const panel = sizePanel(app.drawApp());
      if (panel !== PAGE_EMPTY)
        wrong.push(
          `scan deleted at ${deletesScanAt}; ${order.join(', then ')}: the card showed ${panel}`
        );
    }
  }
  return wrong;
};

const before = (order, first, second) => order.indexOf(first) < order.indexOf(second);

test('a Clear all whose repair ends while the tab is in the background shows the cleared cache when the tab comes back', async () => {
  const shippedDocument = globalThis.document;
  const tab = tabDocument();
  globalThis.document = tab.page;
  try {
    const steps = {
      'the tab goes to the background': () => tab.show(false),
      'the tab comes back': () => tab.show(true),
      'the Clear all ends': (app) => app.clearAllEnds(),
      'its repair ends': (app) => app.repairEnds()
    };
    const wrong = await ordersShowingTheOldFigure(
      steps,
      (order) =>
        before(order, 'the tab goes to the background', 'the tab comes back') &&
        before(order, 'the Clear all ends', 'its repair ends')
    );
    assert.deepEqual(
      wrong,
      [],
      'after a finished Clear all the Cache Size card kept the pre-clear figure in these orders:\n' +
        wrong.join('\n')
    );
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('a Clear all whose repair ends while the person is on another page shows the cleared cache when they come back', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const steps = {
      'the person opens another page': (app) => app.leaveCard(),
      'the person comes back to Management': (app) => app.openCard(),
      'the Clear all ends': (app) => app.clearAllEnds(),
      'its repair ends': (app) => app.repairEnds()
    };
    const wrong = await ordersShowingTheOldFigure(
      steps,
      (order) =>
        before(order, 'the person opens another page', 'the person comes back to Management') &&
        before(order, 'the Clear all ends', 'its repair ends')
    );
    assert.deepEqual(
      wrong,
      [],
      'after a finished Clear all the Cache Size card kept the pre-clear figure in these orders:\n' +
        wrong.join('\n')
    );
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('a finished Clear all stops showing the pre-clear size as current while its repair still runs', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const app = await clearAllRunning();
    // The server deletes the saved scan at the run end, before the Complete event; the repair runs on.
    app.clearAllEnds();
    const panel = sizePanel(await app.settle());
    assert.equal(
      panel,
      PAGE_EMPTY,
      `after a finished Clear all, while its repair still ran, the Cache Size card showed ${panel} ` +
        'for a scan the server had already deleted'
    );
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('an older rsync check that fails after a newer one answered leaves the newer answer on the card', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const wrong = [];
    for (const order of ordersOf(['the first check fails', 'the second check answers'])) {
      const checks = [];
      const isRsyncAvailable = () => {
        const check = Promise.withResolvers();
        checks.push(check);
        return check.promise;
      };
      // The person opens Management while the server restarts: the socket is still down.
      const app = await openManagement({ scan: { ...savedScan } }, isRsyncAvailable, false);
      await app.openCard();
      await app.settle();
      // The socket comes back, and the card checks rsync again.
      app.signalR.isConnected = true;
      await app.settle();
      assert.equal(
        checks.length,
        2,
        'the card did not check rsync again when the socket came back'
      );
      const answers = {
        'the first check fails': () => checks[0].reject(new Error('Gateway Timeout')),
        'the second check answers': () => checks[1].resolve({ available: true })
      };
      for (const step of order) {
        answers[step]();
        await app.settle();
      }
      const elements = elementsIn(app.drawApp());
      const failureShown = elements.some(
        (element) =>
          typeName(element) === 'ErrorBlock' &&
          element.props.title === translate('management.cache.errors.checkRsync')
      );
      const rsyncShown = elements.some(
        (element) =>
          typeName(element) === 'Button' &&
          element.props.children === translate('management.cache.deleteModes.rsync')
      );
      if (failureShown || !rsyncShown)
        wrong.push(
          `${order.join(', then ')}: ` +
            `${failureShown ? '"could not check rsync" shown' : 'no check failure shown'}, ` +
            `${rsyncShown ? 'rsync offered' : 'rsync not offered'}`
        );
    }
    assert.deepEqual(
      wrong,
      [],
      'rsync is installed and the newest check said so, but the card showed otherwise in these orders:\n' +
        wrong.join('\n')
    );
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('the disk cache card draws the delete mode saved in another window when the config updates', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const api = {
      getCacheSize: async () => ({ ...savedScan }),
      isRsyncAvailable: async () => ({ available: false }),
      clearDatasourceCache: async () => ({ operationId: 'clear-alpha' }),
      clearAllCache: async () => ({ operationId: 'clear-all' }),
      setCacheDeleteMode: async (deleteMode) => ({ deleteMode })
    };
    const card = await mountCard(api, () => undefined);
    card.drawCard();
    await card.settle();

    card.config.cacheDeleteMode = 'full';
    const updated = card.drawCard();
    const buttons = elementsIn(updated).filter((element) => typeName(element) === 'Button');
    const preserve = buttons.find(
      (element) => element.props.children === translate('management.cache.deleteModes.preserve')
    );
    const removeAll = buttons.find(
      (element) => element.props.children === translate('management.cache.deleteModes.removeAll')
    );
    assert.equal(removeAll?.props.variant, 'filled');
    assert.equal(preserve?.props.variant, 'default');
  } finally {
    globalThis.document = shippedDocument;
  }
});

const quietApi = {
  getCacheSize: async () => ({ ...savedScan }),
  isRsyncAvailable: async () => ({ available: false })
};

/** A cache clear of `datasource` (null: of every disk) as the page's run list holds it. */
const runningClear = (datasource, status = 'running') =>
  storeModules.deriveRuns(
    pushRun(
      storeModules,
      storeModules.createRunStoreState(),
      operationRunRow('clear', {
        operationType: 'cacheClearing',
        name: 'Cache Clearing',
        message: 'signalr.cacheClear.clearing',
        status,
        datasource
      })
    )
  );

/** The disks whose Clear button spins, and the words of "Clear all". */
const busyClears = (tree) => {
  const spinning = elementsIn(tree)
    .filter((element) => typeName(element) === 'DatasourceListItem')
    .filter((item) =>
      elementsIn(item).some(
        (element) =>
          typeName(element) === 'Button' &&
          element.props.color === 'destructive' &&
          element.props.loading
      )
    )
    .map((item) => item.props.name);
  const menu = elementsIn(tree).find((element) => typeName(element) === 'SectionActionsMenu');
  const clearAll = elementsIn(menu.props.children(() => undefined)).find(
    (element) => typeName(element) === 'ActionMenuDangerItem'
  );
  return { spinning, clearAll: clearAll.props.children };
};

test('the spinner stands on the disk the running clear was asked for', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const clearAll = translate('common.clearAll');
    const clearing = translate('common.clearing');
    // A page that was just loaded, or another window: this card never opened the dialog.
    const card = await mountCard(quietApi, () => undefined);
    await card.settle();
    assert.deepEqual(busyClears(card.drawCard()), { spinning: [], clearAll });

    card.runList.runs = runningClear('beta');
    assert.deepEqual(busyClears(card.drawCard()), { spinning: ['beta'], clearAll });

    card.runList.runs = runningClear(null);
    assert.deepEqual(busyClears(card.drawCard()), { spinning: [], clearAll: clearing });

    card.runList.runs = runningClear(null, 'queued');
    assert.deepEqual(busyClears(card.drawCard()), { spinning: [], clearAll });
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('a dialog that was closed again moves no spinner, and keeps its words while it fades', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const card = await mountCard(quietApi, () => undefined);
    const opened = (await card.settle()).at(-1);
    elementsIn(opened)
      .find((element) => typeName(element) === 'Button' && element.props.color === 'destructive')
      .props.onClick({ stopPropagation: () => undefined });
    const [asking] = ofType(card.drawCard(), 'ConfirmationModal');
    assert.equal(asking.props.opened, true, 'the Clear button did not open the dialog');
    asking.props.onClose();

    // Another window clears every disk.
    card.runList.runs = runningClear(null);
    const after = card.drawCard();
    const [fading] = ofType(after, 'ConfirmationModal');
    assert.equal(fading.props.opened, false);
    assert.equal(
      fading.props.title,
      translate('management.cache.confirmClear', { datasource: 'alpha' })
    );
    assert.equal(fading.props.confirmLabel, asking.props.confirmLabel);
    assert.deepEqual(busyClears(after), {
      spinning: [],
      clearAll: translate('common.clearing')
    });
  } finally {
    globalThis.document = shippedDocument;
  }
});

test('a read-only cache folder shows the saved size and starts no scan', async () => {
  const shippedDocument = globalThis.document;
  globalThis.document = tabDocument().page;
  try {
    const asked = [];
    const card = await mountCard(
      {
        ...quietApi,
        getCacheSize: async (force) => {
          asked.push(force);
          return { ...savedScan };
        }
      },
      () => undefined,
      { mockMode: false },
      true
    );
    const shown = (await card.settle()).at(-1);
    assert.equal(sizePanel(shown), 'the figure');
    assert.deepEqual(
      elementsIn(shown).filter((element) => element.props.children === 'earlier').length,
      1,
      'the time of the saved scan is missing'
    );
    assert.equal(asked.length, 1);
    assert.notEqual(asked[0], true, 'the read started a scan');
  } finally {
    globalThis.document = shippedDocument;
  }
});
