import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test, { mock } from 'node:test';
import ts from 'typescript';
import {
  bindLifted,
  bulkRemovalCard,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  moduleUrl,
  loadNotificationModules,
  locales,
  operationRunRow,
  parseSource,
  pushRun
} from './transpile-module.mjs';

/**
 * The notification registry is the only place a SignalR lifecycle event reaches a card's text, and
 * an event nobody subscribes fails silently: no error, no exception, no failing render, just a card
 * that never says anything. So these tests read the real NOTIFICATION_REGISTRY and drive the real
 * handler builders over it.
 *
 * Most entries do NOT name their events as literals - the builders derive the triple from an
 * `eventPrefix` - so the walk below expands the prefix rather than searching the source text. A
 * grep for `DatabaseResetStarted` finds nothing in the registry and proves nothing either way.
 */

const REGISTRY_PATH = 'src/contexts/notifications/notificationRegistry.ts';
const HANDLERS_PATH = 'src/contexts/notifications/useNotificationHandlers.ts';
const CONTEXT_PATH = 'src/contexts/notifications/NotificationsContext.tsx';

/**
 * The events whose subscription moved when the hand-built handlers were folded into the registry.
 * Each must be subscribed exactly once: missing means a silent card, twice means two cards.
 */
const CLOSED_EVENT_LIST = [
  'DatabaseResetStarted',
  'DatabaseResetProgress',
  'DatabaseResetComplete',
  'EpicGameMappingsUpdated',
  'XboxGameMappingsUpdated',
  'SteamSessionError'
];

const I18N_STUB = moduleUrl(`export default { t: (key) => key, exists: () => false };`);
const i18nStub = { t: (key) => key };
const modules = await loadNotificationModules(I18N_STUB);
const localizedModules = new Map();
const loadLocalizedModules = async (locale) => {
  if (localizedModules.has(locale)) return localizedModules.get(locale);
  const { signalr, errors, management } = locales[locale];
  const shared = {
    'signalr.evictionScan.detectingGames': signalr.evictionScan.detectingGames,
    'signalr.evictionScan.scanning': signalr.evictionScan.scanning,
    'signalr.logProcessing.failed': signalr.logProcessing.failed,
    'signalr.logProcessing.failedForDatasource': signalr.logProcessing.failedForDatasource,
    'signalr.logProcessing.failedForDatasourceWithError':
      signalr.logProcessing.failedForDatasourceWithError,
    'signalr.cacheClear.cleared': signalr.cacheClear.cleared,
    'signalr.cacheClear.clearedAcross': signalr.cacheClear.clearedAcross,
    'signalr.cacheClear.completed': signalr.cacheClear.completed,
    'signalr.generic.interruptedByRestart': signalr.generic.interruptedByRestart,
    'signalr.generic.canceled': signalr.generic.canceled,
    'signalr.generic.failedWithDetail': signalr.generic.failedWithDetail,
    'errors.logs.mountNotAnswering': errors.logs.mountNotAnswering,
    'signalr.logRemoval.error.fatal': signalr.logRemoval.error.fatal,
    'management.database.import.completed': management.database.import.completed
  };
  const messages =
    locale === 'zh'
      ? {
          ...shared,
          'signalr.logProcessing.progress': '处理中: {{mbProcessed}} MB / {{mbTotal}} MB',
          'signalr.logProcessing.progressSource':
            '{{datasourceName}}：处理中：{{mbProcessed}} MB / {{mbTotal}} MB',
          'signalr.logProcessing.recoveryDetail': '已处理 {{entriesProcessed}} 条条目',
          'signalr.cacheClear.starting': '开始删除缓存...',
          'signalr.cacheClear.forDatasource': '{{datasource}}：{{message}}'
        }
      : {
          ...shared,
          'signalr.logProcessing.progress': 'Processing: {{mbProcessed}} MB of {{mbTotal}} MB',
          'signalr.logProcessing.progressSource':
            '{{datasourceName}}: Processing: {{mbProcessed}} MB of {{mbTotal}} MB',
          'signalr.logProcessing.recoveryDetail': '{{entriesProcessed}} entries processed',
          'signalr.cacheClear.starting': 'Starting cache deletion...',
          'signalr.cacheClear.clearing': 'Clearing cache...',
          'signalr.cacheClear.forDatasource': '{{datasource}}: {{message}}'
        };
  const i18n = moduleUrl(`
    const messages = ${JSON.stringify(messages)};
    export default {
      exists: (key) => Object.hasOwn(messages, key),
      t: (key, context = {}) => (messages[key] ?? key).replace(/{{(\\w+)}}/g, (token, name) =>
        context[name] === undefined ? token : String(context[name]))
    };
  `);
  const loaded = await loadNotificationModules(i18n);
  localizedModules.set(locale, loaded);
  return loaded;
};
const {
  AUTO_DISMISS_DELAY_MS,
  NOTIFICATION_ANIMATION_DURATION_MS,
  buildAnnouncementHandler,
  buildCompleteHandler,
  buildProgressHandler,
  buildStartedHandler,
  isTerminalNotificationStatus
} = modules;

// ── Reading the real registry ───────────────────────────────────────────────

const registryArray = (sourceFile) =>
  findSoleNode(
    sourceFile,
    'NOTIFICATION_REGISTRY declaration',
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(sourceFile) === 'NOTIFICATION_REGISTRY' &&
      node.initializer !== undefined &&
      ts.isArrayLiteralExpression(node.initializer)
  ).initializer;

/** The object literal an entry is written as, whether it is a bare literal or a builder call. */
const entryObject = (element) => (ts.isCallExpression(element) ? element.arguments[0] : element);

const propertyOf = (node, name, sourceFile) =>
  node && ts.isObjectLiteralExpression(node)
    ? node.properties.find(
        (property) =>
          ts.isPropertyAssignment(property) && property.name.getText(sourceFile) === name
      )
    : undefined;

const stringOf = (node, name, sourceFile) => {
  const property = propertyOf(node, name, sourceFile);
  return property && ts.isStringLiteral(property.initializer)
    ? property.initializer.text
    : undefined;
};

/** Every SignalR event name an entry subscribes, with `eventPrefix` expanded into its triple. */
const declaredEvents = (element, sourceFile) => {
  const object = entryObject(element);
  const events = propertyOf(object, 'events', sourceFile);
  if (events) {
    return ['started', 'progress', 'complete']
      .map((phase) => stringOf(events.initializer, phase, sourceFile))
      .filter((name) => name !== undefined);
  }

  // No events block and no prefix at all: a metadata-only entry, which subscribes nothing by design.
  if (!propertyOf(object, 'eventPrefix', sourceFile)) return [];

  const prefix = stringOf(object, 'eventPrefix', sourceFile);
  // A prefix written as anything but a literal - a const reference, a template - would be read as
  // zero events, and zero events is exactly what a lost subscription looks like. Stop instead.
  assert.ok(
    prefix,
    `eventPrefix is not a string literal in the ${stringOf(object, 'type', sourceFile)} entry`
  );
  return [
    `${prefix}Started`,
    `${prefix}Progress`,
    stringOf(object, 'completeEvent', sourceFile) ?? `${prefix}Complete`
  ];
};

/**
 * The registry's own entry for `type`, evaluated with its free variables supplied by name. A
 * missing or renamed name throws a ReferenceError, which is the only warning these scripts get.
 */
const liftRegistryEntry = (type, bindings) => {
  const sourceFile = parseSource(REGISTRY_PATH);
  const element = registryArray(sourceFile).elements.find(
    (candidate) => stringOf(entryObject(candidate), 'type', sourceFile) === type
  );
  assert.ok(element, `${type} is not in NOTIFICATION_REGISTRY`);
  return bindLifted(`() => (${element.getText(sourceFile)})`, bindings)();
};

const loadRegistryEntries = async () => {
  const constantsUrl = await compileToUrl('../src/contexts/notifications/constants.ts');
  const stageKeyUrl = await compileToUrl('../src/utils/stageKeyMessage.ts', {
    '@/i18n': I18N_STUB
  });
  const entriesUrl = await compileToUrl('../src/contexts/notifications/registryEntries.ts', {
    './constants': constantsUrl,
    '@utils/stageKeyMessage': stageKeyUrl,
    '@/i18n': I18N_STUB
  });
  return await import(entriesUrl);
};

/**
 * The subscribe loop itself, ready to call. It is the only place a declared event becomes a live
 * subscription, and it has no name of its own - it is the body of the hook's single effect - so a
 * test that drives the phase builders instead still proves nothing about what is subscribed.
 */
const liftSubscribeEffect = (bindings) => {
  const sourceFile = parseSource(HANDLERS_PATH);
  const effect = findSoleNode(
    sourceFile,
    'useEffect call',
    (node) => ts.isCallExpression(node) && node.expression.getText(sourceFile) === 'useEffect'
  );
  return bindLifted(effect.arguments[0].getText(sourceFile), bindings);
};

/** Records every detail patch a handler dispatches, built against `existing`. */
const recordPatches = (existing) => {
  const patches = [];
  const dispatchDetail = (operationId, build, source) =>
    patches.push({ operationId, source, patch: build(existing) });
  return { patches, dispatchDetail };
};

// ── The four entries that own the closed list ───────────────────────────────

/** The only closed-list entry with all three lifecycle phases. */
const liftDatabaseResetEntry = async () => {
  const registryEntries = await loadRegistryEntries();
  return liftRegistryEntry('database_reset', {
    buildStandardOperationEntry: registryEntries.buildStandardOperationEntry,
    stageKeyMessage: registryEntries.stageKeyMessage,
    cappedProgress: registryEntries.cappedProgress,
    operationIdDetails: registryEntries.operationIdDetails,
    GENERIC_FAILURE_I18N_KEY: modules.GENERIC_FAILURE_I18N_KEY,
    CANCEL_TOOLTIP: { databaseReset: 'common.notifications.cancel.databaseReset' },
    translateRecoveryStage: (stageKey, context, fallbackKey) => stageKey ?? fallbackKey,
    formatDatabaseResetProgressMessage: (event) => `resetting:${event.percentComplete}`,
    formatDatabaseResetCompleteMessage: () => 'reset complete',
    i18n: i18nStub
  });
};

/** The three announcement entries, whose single event is already terminal. */
const liftEpicCatalogEntry = () =>
  liftRegistryEntry('epic_catalog_update', {
    i18n: i18nStub,
    formatEpicGameMappingsUpdatedMessage: (event) => `total:${event.totalGames}`
  });

const liftXboxCatalogEntry = () =>
  liftRegistryEntry('xbox_catalog_update', {
    i18n: i18nStub,
    formatXboxGameMappingsUpdatedMessage: (event) => `new:${event.newMappings ?? 0}`
  });

const liftSteamSessionErrorEntry = () =>
  liftRegistryEntry('steam_session_error', { i18n: i18nStub });

// ── The browser's own cards, lifted from the provider ───────────────────────

const APP_EVENTS = {
  NOTIFICATION_REMOVING: 'removing',
  NOTIFICATION_VISIBILITY_CHANGE: 'visibility-change',
  SHOW_TOAST: 'show-toast'
};

/**
 * The provider's own-card functions bound to one set of refs: the announcement path, the toast
 * bridge, the popup timer and the exit fade, as they ship.
 */
const liftLocalCards = ({ keepVisible = false } = {}) => {
  const localRef = { current: [] };
  const removing = [];
  const listeners = new Map();
  const window = {
    dispatchEvent: (event) => removing.push(event.detail.notificationId),
    addEventListener: (name, handler) => listeners.set(name, handler),
    removeEventListener: () => undefined
  };
  const commit = () => undefined;
  const shouldAutoDismiss = () => !keepVisible;
  const lift = (hook, marker, bindings) =>
    bindLifted(liftHookCallback(CONTEXT_PATH, hook, marker), bindings);
  const fadeLocal = lift('useCallback', 'fadingRef.current.add(id)', {
    localRef,
    fadingRef: { current: new Set() },
    window,
    APP_EVENTS,
    NOTIFICATION_ANIMATION_DURATION_MS,
    commit
  });
  const scheduleAutoDismiss = lift('useCallback', 'A bulk card ends by the ending rules', {
    shouldAutoDismiss,
    autoDismissTimersRef: { current: new Map() },
    localRef,
    isTerminalNotificationStatus,
    isKeptBulkCard: modules.isKeptBulkCard,
    fadeLocal,
    AUTO_DISMISS_DELAY_MS
  });
  const showAnnouncement = lift('useCallback', 'One card per announcement type', {
    localRef,
    scheduleAutoDismiss,
    commit
  });
  const addNotification = lift('useCallback', 'Every call opens its own card', {
    localRef,
    isTerminalNotificationStatus,
    scheduleAutoDismiss,
    commit
  });
  lift('useEffect', 'handleShowToast', {
    addNotification,
    window,
    APP_EVENTS
  })();
  const updateNotification = lift('useCallback', "The server owns a run's state", {
    localRef,
    isTerminalNotificationStatus,
    shouldAutoDismiss,
    fadeLocal,
    scheduleAutoDismiss,
    settleBulk: () => undefined,
    commit
  });
  lift('useEffect', 'handleNotificationVisibilityChange', {
    shouldAutoDismiss,
    autoDismissTimersRef: { current: new Map() },
    storeRef: { current: modules.createRunStoreState() },
    releaseKeptSuccess: modules.releaseKeptSuccess,
    localRef,
    isTerminalNotificationStatus,
    fadeLocal,
    scheduleAutoDismiss,
    fadeLeavingRuns: () => undefined,
    commit,
    window,
    APP_EVENTS
  })();
  return {
    localRef,
    removing,
    addNotification,
    showAnnouncement,
    showToast: (detail) => listeners.get(APP_EVENTS.SHOW_TOAST)({ detail }),
    turnKeepVisibleOff: () => {
      keepVisible = false;
      listeners.get(APP_EVENTS.NOTIFICATION_VISIBILITY_CHANGE)();
    },
    turnKeepVisibleOn: () => {
      keepVisible = true;
      listeners.get(APP_EVENTS.NOTIFICATION_VISIBILITY_CHANGE)();
    },
    updateNotification
  };
};

// ── The closed list ─────────────────────────────────────────────────────────

test('no two registry entries claim the same notification type', () => {
  const sourceFile = parseSource(REGISTRY_PATH);
  const types = registryArray(sourceFile).elements.map((element) =>
    stringOf(entryObject(element), 'type', sourceFile)
  );

  assert.ok(
    types.every((type) => typeof type === 'string'),
    'a registry entry declares no type'
  );
  const duplicated = types.filter((type, index) => types.indexOf(type) !== index);
  assert.deepEqual(duplicated, [], `types claimed twice: ${duplicated.join(', ')}`);
});

test('each event in the closed list is subscribed exactly once', () => {
  const sourceFile = parseSource(REGISTRY_PATH);
  const counts = new Map();
  for (const element of registryArray(sourceFile).elements) {
    for (const event of declaredEvents(element, sourceFile)) {
      counts.set(event, (counts.get(event) ?? 0) + 1);
    }
  }

  const duplicated = [...counts]
    .filter(([, count]) => count > 1)
    .map(([event, count]) => `${event} (${count})`);
  assert.deepEqual(duplicated, [], `subscribed more than once: ${duplicated.join(', ')}`);

  for (const event of CLOSED_EVENT_LIST) {
    assert.equal(
      counts.get(event) ?? 0,
      1,
      `${event} is subscribed ${counts.get(event) ?? 0} times`
    );
  }
});

test('the loop subscribes exactly the events its entries declare, plus the run rows', async () => {
  const registry = [
    await liftDatabaseResetEntry(),
    liftEpicCatalogEntry(),
    liftXboxCatalogEntry(),
    liftSteamSessionErrorEntry()
  ];

  const subscribed = [];
  liftSubscribeEffect({
    on: (eventName) => subscribed.push(eventName),
    off: () => undefined,
    registry,
    dispatchDetail: () => undefined,
    showAnnouncement: () => undefined,
    handleRun: () => undefined,
    buildStartedHandler,
    buildProgressHandler,
    buildCompleteHandler,
    buildAnnouncementHandler
  })();

  // The run rows are subscribed once per mount rather than per entry, so they belong in the
  // expected set; the old wait-queue pair is no longer read at all.
  assert.deepEqual([...subscribed].sort(), [...CLOSED_EVENT_LIST, 'OperationUpdated'].sort());
});

test('the Steam auth refetch keeps its own SteamSessionError subscription', () => {
  const source = readFileSync(
    new URL('../src/contexts/SteamAuthContext.tsx', import.meta.url),
    'utf8'
  );
  assert.match(source, /signalR\.on\('SteamSessionError', handleSteamSessionError\)/);
  assert.match(source, /signalR\.off\('SteamSessionError', handleSteamSessionError\)/);
});

// ── The announcements and the toast bridge ─────────────────────────────

test('a Steam session error is a red card that stays until closed, with no timer', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    const entry = liftSteamSessionErrorEntry();
    const handleError = buildAnnouncementHandler(entry, entry.complete, cards.showAnnouncement);

    handleError({
      errorType: 'RateLimited',
      titleStageKey: 'signalr.steamSession.errorTitle.rateLimited',
      stageKey: 'signalr.steamSession.rateLimited'
    });
    assert.equal(cards.localRef.current.length, 1);
    const [card] = cards.localRef.current;
    assert.equal(card.type, 'steam_session_error');
    assert.equal(card.status, 'failed');
    assert.equal(card.message, 'signalr.steamSession.errorTitle.rateLimited');
    assert.equal(card.detailMessage, 'signalr.steamSession.rateLimited');

    mock.timers.tick(10 * 60 * 1000);
    assert.equal(cards.localRef.current.length, 1, 'no timer removes the Steam session error');
    assert.deepEqual(cards.removing, []);

    handleError({
      errorType: 'AutoLogout',
      titleStageKey: 'signalr.steamSession.errorTitle.autoLogout',
      stageKey: 'signalr.steamSession.autoLogout'
    });
    assert.equal(cards.localRef.current.length, 1, 'a newer error replaces the card');
    assert.equal(cards.localRef.current[0].message, 'signalr.steamSession.errorTitle.autoLogout');
  } finally {
    mock.timers.reset();
  }
});

test('a Steam error with no title key of its own still gets a title', () => {
  const cards = liftLocalCards();
  const entry = liftSteamSessionErrorEntry();
  buildAnnouncementHandler(
    entry,
    entry.complete,
    cards.showAnnouncement
  )({
    errorType: 'AnErrorTypeNobodyHasAddedYet'
  });
  assert.equal(cards.localRef.current[0].message, 'signalr.steamSession.errorTitle.generic');
});

test('an Xbox catalog update with counts leaves after the one popup time; one with none raises nothing', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    const entry = liftXboxCatalogEntry();
    const handleUpdate = buildAnnouncementHandler(entry, entry.complete, cards.showAnnouncement);

    // The gate reads the two counts and nothing else, so this is what a download resolution looks
    // like to it: the source and the resolved count are along for the ride.
    handleUpdate({ source: 'xbox-download-resolution', resolvedCount: 3 });
    assert.deepEqual(
      cards.localRef.current,
      [],
      'an update with neither count must not raise a card'
    );

    handleUpdate({ source: 'xbox-mapping', newMappings: 2, newPatterns: 0 });
    assert.equal(cards.localRef.current.length, 1);
    const [card] = cards.localRef.current;
    assert.equal(card.type, 'xbox_catalog_update');
    assert.equal(card.status, 'completed');
    assert.equal(card.message, 'notifications.xboxGameMappingsUpdated.title');

    mock.timers.tick(AUTO_DISMISS_DELAY_MS - 1);
    assert.equal(cards.localRef.current.length, 1);
    mock.timers.tick(1);
    assert.deepEqual(cards.removing, ['xbox_catalog_update'], 'the exit fade starts');
    mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(cards.localRef.current, []);
  } finally {
    mock.timers.reset();
  }
});

test('an Epic catalog merge that changed nothing raises no card', () => {
  const cards = liftLocalCards();
  const entry = liftEpicCatalogEntry();
  const handleUpdate = buildAnnouncementHandler(entry, entry.complete, cards.showAnnouncement);

  handleUpdate({ totalGames: 900, newGames: 0, updatedGames: 0 });
  assert.deepEqual(cards.localRef.current, []);

  handleUpdate({ totalGames: 900, newGames: 4, updatedGames: 1 });
  assert.equal(cards.localRef.current.length, 1);
  assert.equal(cards.localRef.current[0].type, 'epic_catalog_update');
  assert.equal(cards.localRef.current[0].status, 'completed');
  assert.equal(cards.localRef.current[0].message, 'notifications.epicGameMappingsUpdated.title');
  assert.equal(cards.localRef.current[0].detailMessage, 'total:900');
});

test('a toast leaves after the one popup time, and stays while Keep Notifications Visible is on', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.showToast({ type: 'success', message: 'Settings saved' });
    assert.equal(cards.localRef.current.length, 1);
    assert.equal(cards.localRef.current[0].type, 'generic');
    mock.timers.tick(AUTO_DISMISS_DELAY_MS - 1);
    assert.equal(cards.localRef.current.length, 1);
    mock.timers.tick(1);
    assert.deepEqual(cards.removing, [cards.localRef.current[0].id]);
    mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(cards.localRef.current, []);

    const kept = liftLocalCards({ keepVisible: true });
    kept.showToast({ type: 'error', message: 'Save failed' });
    mock.timers.tick(10 * 60 * 1000);
    assert.equal(kept.localRef.current.length, 1);
  } finally {
    mock.timers.reset();
  }
});

test('with Keep Notifications Visible on no popup leaves by itself, and turning it off gives each the popup time', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const keepVisible of [true, false]) {
      const cards = liftLocalCards({ keepVisible });
      cards.showToast({ type: 'success', message: 'Settings saved' });
      cards.showToast({ type: 'error', message: 'Failed to save theme' });
      cards.showAnnouncement({
        type: 'xbox_catalog_update',
        status: 'completed',
        message: 'notifications.xboxGameMappingsUpdated.title'
      });
      // Two ticks: the fade timer the hold starts does not fire inside the same tick.
      mock.timers.tick(AUTO_DISMISS_DELAY_MS);
      mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
      assert.equal(cards.localRef.current.length, keepVisible ? 3 : 0, `keep=${keepVisible}`);
      if (!keepVisible) continue;

      cards.turnKeepVisibleOff();
      mock.timers.tick(AUTO_DISMISS_DELAY_MS - 1);
      assert.equal(cards.localRef.current.length, 3, 'each held popup gets the full popup time');
      mock.timers.tick(1);
      mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
      assert.deepEqual(cards.localRef.current, []);
    }
  } finally {
    mock.timers.reset();
  }
});

test('an error toast is red and carries its reason; success and info toasts stay completed', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.showToast({
      type: 'error',
      message: 'Failed to close the notification',
      error: 'Server unreachable'
    });
    cards.showToast({ type: 'success', message: 'Settings saved' });
    cards.showToast({ type: 'info', message: 'Theme applied' });
    const card = (message) => cards.localRef.current.find((c) => c.message === message);
    assert.equal(card('Failed to close the notification').status, 'failed');
    assert.equal(card('Failed to close the notification').error, 'Server unreachable');
    assert.equal(card('Settings saved').status, 'completed');
    assert.equal(card('Settings saved').error, undefined);
    assert.equal(card('Theme applied').status, 'completed');
    assert.equal(card('Theme applied').error, undefined);
  } finally {
    mock.timers.reset();
  }
});

test('a popup whose popup time started stays when Keep Notifications Visible is turned on', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.showToast({ type: 'success', message: 'Settings saved' });
    mock.timers.tick(2000);
    cards.turnKeepVisibleOn();
    mock.timers.tick(AUTO_DISMISS_DELAY_MS);
    mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
    assert.equal(cards.localRef.current.length, 1);
    assert.deepEqual(cards.removing, []);
  } finally {
    mock.timers.reset();
  }
});

test('a canceled batch leaves on its own unless Keep Notifications Visible is on, and a failed batch stays', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const [keepVisible, status, leaves] of [
      [false, 'canceled', true],
      [true, 'canceled', false],
      [false, 'failed', false]
    ]) {
      const cards = liftLocalCards({ keepVisible });
      cards.localRef.current = [bulkRemovalCard({})];
      cards.updateNotification('bulk', {
        status,
        details: status === 'canceled' ? { canceled: true } : {}
      });
      // Two ticks: the fade timer the hold starts does not fire inside the same tick.
      mock.timers.tick(10 * 60 * 1000);
      mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
      const label = `${status} keep=${keepVisible}`;
      assert.deepEqual(cards.removing, leaves ? ['bulk'] : [], label);
      assert.equal(cards.localRef.current.length, leaves ? 0 : 1, label);
    }
  } finally {
    mock.timers.reset();
  }
});

/** The shipped batch finalizer, canceling the batch card in `cards` after one of three items failed. */
const cancelBatchWithFailure = (cards) =>
  bindLifted(
    liftConstArrow(
      'src/components/features/management/game-detection/cacheRemovalHelpers.ts',
      'finalizeBulkRemovalNotification'
    ),
    { FULL_PROGRESS_PERCENT: modules.FULL_PROGRESS_PERCENT }
  )({
    id: 'bulk',
    succeeded: 1,
    failed: 1,
    total: 3,
    canceled: true,
    t: (key) => key,
    updateNotification: cards.updateNotification,
    text: {
      canceledKey: 'canceled',
      canceledWithFailuresKey: 'canceledWithFailures',
      partialFailureKey: 'partialFailure',
      completeKey: 'complete'
    }
  });

test('a canceled batch keeps an item failure that never reached the server as a red card that stays', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.localRef.current = [bulkRemovalCard({ itemOperationIds: [], failedWithoutRun: true })];
    cancelBatchWithFailure(cards);
    mock.timers.tick(10 * 60 * 1000);
    assert.deepEqual(cards.removing, [], 'no card with a failure only it holds leaves on its own');
    assert.deepEqual(
      cards.localRef.current.map((card) => `${card.status}:${card.message}`),
      ['failed:canceledWithFailures']
    );
    assert.equal(cards.localRef.current[0].details.canceled, false, 'drawn red, not gray');
  } finally {
    mock.timers.reset();
  }
});

test('a canceled batch leaves, and an item failure the server kept shows as its own red card', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.localRef.current = [bulkRemovalCard({ itemOperationIds: ['I1'] })];
    const store = pushRun(
      modules,
      modules.createRunStoreState(),
      operationRunRow('I1', {
        operationType: 'gameRemoval',
        name: 'Game Removal',
        status: 'failed',
        retained: true
      }),
      cards.localRef.current
    );
    const drawn = () =>
      modules
        .deriveNotifications(store, cards.localRef.current)
        .map((card) => `${card.id}:${card.status}`);
    assert.deepEqual(drawn(), ['bulk:running'], 'the kept item is folded into its batch card');

    cancelBatchWithFailure(cards);
    mock.timers.tick(10 * 60 * 1000);
    mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(cards.removing, ['bulk']);
    assert.deepEqual(drawn(), ['I1:failed']);
  } finally {
    mock.timers.reset();
  }
});

test('a finished batch with some failed items is an amber card that stays until closed', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const cards = liftLocalCards();
    cards.localRef.current = [bulkRemovalCard({ itemOperationIds: [] })];
    bindLifted(
      liftConstArrow(
        'src/components/features/management/game-detection/cacheRemovalHelpers.ts',
        'finalizeBulkRemovalNotification'
      ),
      { FULL_PROGRESS_PERCENT: modules.FULL_PROGRESS_PERCENT }
    )({
      id: 'bulk',
      succeeded: 2,
      failed: 1,
      total: 3,
      canceled: false,
      t: (key) => key,
      updateNotification: cards.updateNotification,
      text: { partialFailureKey: 'partialFailure', completeKey: 'complete' }
    });
    mock.timers.tick(10 * 60 * 1000);
    assert.deepEqual(cards.removing, [], 'an amber batch card does not leave on its own');
    const [card] = cards.localRef.current;
    assert.equal(card.status, 'completed');
    assert.equal(card.details.notificationType, 'warning');
  } finally {
    mock.timers.reset();
  }
});

test('a local amber card stays until closed, and a local green card leaves', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const [notificationType, leaves] of [
      ['warning', false],
      ['success', true]
    ]) {
      const cards = liftLocalCards();
      const id = cards.addNotification({
        type: 'generic',
        status: 'completed',
        message: 'Deleted the log file',
        details: { notificationType }
      });
      mock.timers.tick(AUTO_DISMISS_DELAY_MS);
      mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
      assert.deepEqual(cards.removing, leaves ? [id] : [], notificationType);
      assert.equal(cards.localRef.current.length, leaves ? 0 : 1, notificationType);
    }
  } finally {
    mock.timers.reset();
  }
});

test('a finished or canceled batch stays for the popup time, also when Keep Notifications Visible is turned off', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const status of ['completed', 'canceled']) {
      for (const path of ['ends', 'setting turned off']) {
        const label = `${status}, ${path}`;
        const cards = liftLocalCards();
        cards.localRef.current = [bulkRemovalCard({}, path === 'ends' ? {} : { status })];
        if (path === 'ends') cards.updateNotification('bulk', { status });
        else cards.turnKeepVisibleOff();
        mock.timers.tick(AUTO_DISMISS_DELAY_MS - 1);
        assert.deepEqual(cards.removing, [], `${label}: still shown`);
        mock.timers.tick(1);
        assert.deepEqual(cards.removing, ['bulk'], `${label}: the fade starts`);
        mock.timers.tick(NOTIFICATION_ANIMATION_DURATION_MS);
        assert.equal(cards.localRef.current.length, 0, label);
      }
    }
  } finally {
    mock.timers.reset();
  }
});

// ── The database reset lifecycle ────────────────────────────────────────────

test('database reset events fill in the text of the card its run row opens', async () => {
  const entry = await liftDatabaseResetEntry();
  assert.deepEqual(entry.events, {
    started: 'DatabaseResetStarted',
    progress: 'DatabaseResetProgress',
    complete: 'DatabaseResetComplete'
  });

  const { patches, dispatchDetail } = recordPatches(undefined);
  buildStartedHandler(entry.started, dispatchDetail)({ operationId: 'reset-1' });
  const handleProgress = buildProgressHandler(entry, entry.progress, dispatchDetail);
  handleProgress({ operationId: 'reset-1', status: 'running', percentComplete: 40 });
  handleProgress({ operationId: 'reset-1', status: 'completed', percentComplete: 100 });
  buildCompleteHandler(
    entry,
    entry.complete,
    dispatchDetail
  )({
    operationId: 'reset-1',
    success: true
  });
  // An event without an operation id belongs to no run.
  handleProgress({ status: 'running', percentComplete: 50 });

  assert.deepEqual(
    patches.map(({ operationId, source, patch }) => [operationId, source, patch.message]),
    [
      ['reset-1', 'event', 'signalr.dbReset.starting'],
      ['reset-1', 'event', 'resetting:40'],
      ['reset-1', 'completion', 'reset complete'],
      ['reset-1', 'completion', 'reset complete']
    ]
  );
  assert.equal(patches[1].patch.progress, 40);
  assert.equal(patches[2].patch.progress, 100);
});

for (const status of ['completed', 'failed', 'canceled']) {
  for (const configured of [false, true]) {
    test(`${status} completion text with a ${configured ? 'present' : 'missing'} message callback`, () => {
      const existing = {
        id: 'active-card',
        type: 'database_reset',
        status: 'running',
        message: 'Meaningful progress',
        detailMessage: 'Kept detail',
        startedAt: new Date(123),
        details: { operationId: 'operation-1' }
      };
      const callbacks = configured
        ? {
            getSuccessMessage: () => 'Required completion sentence',
            getFailureMessage: () => 'Required failure sentence',
            getCanceledMessage: () => 'Required cancellation sentence'
          }
        : {};
      const { patches, dispatchDetail } = recordPatches(existing);
      buildCompleteHandler(
        { type: 'database_reset' },
        callbacks,
        dispatchDetail
      )({
        operationId: 'operation-1',
        success: status === 'completed',
        status,
        ...(status === 'canceled' ? { message: 'Cancellation detail' } : {})
      });
      const [{ source, patch }] = patches;
      assert.equal(source, 'completion');
      // Only a canceled ending clears it, because the last progress line can read as finished.
      assert.equal(
        'detailMessage' in patch,
        status === 'canceled',
        'an unconfigured detail line is left as it was unless the run was canceled'
      );
      assert.equal(patch.detailMessage, undefined);
      const sentences = configured
        ? {
            completed: 'Required completion sentence',
            failed: 'Required failure sentence',
            canceled: 'Required cancellation sentence'
          }
        : {
            completed: 'Meaningful progress',
            failed: 'signalr.generic.failed',
            canceled: 'Cancellation detail'
          };
      assert.equal(patch.message, sentences[status]);
      assert.equal(patch.error, status === 'failed' ? sentences.failed : undefined);
      assert.equal(patch.details.canceled, status === 'canceled' ? true : undefined);
    });
  }
}

for (const locale of ['en', 'zh']) {
  test(`a terminal error sent as a key reads in ${locale}, not as the key`, async () => {
    const localized = await loadLocalizedModules(locale);
    const { patches, dispatchDetail } = recordPatches(undefined);
    localized.buildCompleteHandler(
      { type: 'cache_clearing' },
      {},
      dispatchDetail
    )({
      operationId: 'operation-1',
      success: false,
      status: 'failed',
      error: 'signalr.generic.interruptedByRestart'
    });
    const [{ patch }] = patches;
    const sentence = locales[locale].signalr.generic.interruptedByRestart;
    assert.ok(sentence, `${locale}.json has signalr.generic.interruptedByRestart`);
    assert.equal(patch.message, sentence);
    assert.equal(patch.error, sentence);
  });

  test(`a log removal a restart cut short reads in ${locale}, not as the key`, async () => {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'log_removal'
    );
    const ending = (stageKey, context) => {
      const { patches, dispatchDetail } = recordPatches(undefined);
      localized.buildCompleteHandler(
        entry,
        entry.complete,
        dispatchDetail
      )({
        operationId: 'log-removal-1',
        success: false,
        status: 'failed',
        canceled: false,
        service: 'steam',
        stageKey,
        context
      });
      return patches[0].patch;
    };
    // The log removal event carries the run's ending key and its values, and has no error field.
    const restarted = ending('signalr.generic.interruptedByRestart');
    const sentence = locales[locale].signalr.generic.interruptedByRestart;
    assert.ok(sentence, `${locale}.json has signalr.generic.interruptedByRestart`);
    assert.equal(restarted.message, sentence);
    assert.equal(restarted.error, sentence);
    // The child's own reason rides in context, and the translated failure line omits it.
    const expected = locales[locale].signalr.logRemoval.error.fatal;
    const written = ending('signalr.logRemoval.error.fatal', {
      errorDetail: 'The access.log file is read-only'
    });
    assert.equal(written.message, expected);
    assert.equal(written.error, expected);
    assert.ok(!written.message.includes('The access.log file is read-only'));
  });

  test(`a log processing run a restart cut short reads in ${locale}, as a reload shows it`, async () => {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'log_processing'
    );
    const ending = (message) => {
      const { patches, dispatchDetail } = recordPatches(undefined);
      localized.buildCompleteHandler(
        entry,
        entry.complete,
        dispatchDetail
      )({
        operationId: 'log-processing-1',
        success: false,
        status: 'failed',
        canceled: false,
        message,
        entriesProcessed: 0,
        linesProcessed: 0,
        stageKey: null
      });
      return patches[0].patch;
    };
    // The log processing event carries its failure reason in message and has no error field.
    const restarted = ending('signalr.generic.interruptedByRestart');
    const sentence = locales[locale].signalr.generic.interruptedByRestart;
    assert.ok(sentence, `${locale}.json has signalr.generic.interruptedByRestart`);
    assert.equal(restarted.message, sentence);
    assert.equal(restarted.error, sentence);
    // A sentence the server composed reads as the generic failure line, as the reloaded card does.
    const written = ending('Log processing failed with exit code 1');
    assert.equal(written.message, 'signalr.generic.failed');
    assert.equal(written.error, 'signalr.generic.failed');
  });

  test(`a log processing failure reads in ${locale} from the key and the values the server sends`, async () => {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'log_processing'
    );
    const texts = locales[locale].signalr.logProcessing;
    const ending = (fields) => {
      const { patches, dispatchDetail } = recordPatches(undefined);
      localized.buildCompleteHandler(
        entry,
        entry.complete,
        dispatchDetail
      )({
        operationId: 'log-processing-1',
        success: false,
        status: 'failed',
        canceled: false,
        entriesProcessed: 0,
        linesProcessed: 0,
        stageKey: null,
        ...fields
      });
      return patches[0].patch;
    };
    const plain = ending({ message: 'signalr.logProcessing.failed' });
    assert.equal(plain.message, texts.failed);
    assert.equal(plain.error, texts.failed);
    const named = ending({
      message: 'signalr.logProcessing.failedForDatasource',
      datasource: 'alpha'
    });
    assert.equal(named.message, texts.failedForDatasource.replace('{{datasource}}', 'alpha'));
    const withError = ending({
      message: 'signalr.logProcessing.failedForDatasourceWithError',
      datasource: 'alpha',
      databaseError: 'pool timed out'
    });
    assert.equal(
      withError.message,
      texts.failedForDatasourceWithError.replace('{{datasource}}', 'alpha')
    );
    assert.ok(!withError.message.includes('pool timed out'));
    assert.equal(withError.error, withError.message);
    const withContext = ending({
      message: 'errors.logs.mountNotAnswering',
      context: { path: '/logs/alpha' }
    });
    assert.equal(
      withContext.message,
      locales[locale].errors.logs.mountNotAnswering.replace('{{path}}', '/logs/alpha')
    );
    assert.equal(withContext.error, withContext.message);
    assert.ok(withContext.message.includes('/logs/alpha'));
    // Values the sender left out never reach the person as a bare token.
    const missing = ending({ message: 'signalr.logProcessing.failedForDatasourceWithError' });
    assert.ok(!missing.message.includes('{{'));
  });

  test(`a live game detection failure hides raw text and translates keys in ${locale}`, async () => {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'game_detection'
    );
    const ending = (error) => {
      const { patches, dispatchDetail } = recordPatches(undefined);
      localized.buildCompleteHandler(
        entry,
        entry.complete,
        dispatchDetail
      )({
        operationId: 'game-detect-1',
        success: false,
        status: 'failed',
        error,
        canceled: false
      });
      return patches[0].patch;
    };
    const raw = ending('Disk index corrupt');
    assert.equal(raw.message, locales[locale].signalr.generic.failedWithDetail);
    assert.equal(raw.error, locales[locale].signalr.generic.failedWithDetail);
    assert.ok(!raw.message.includes('Disk index corrupt'));
    const keyed = ending('signalr.generic.interruptedByRestart');
    assert.equal(keyed.message, locales[locale].signalr.generic.interruptedByRestart);
    assert.equal(keyed.error, locales[locale].signalr.generic.interruptedByRestart);
  });

  for (const [type, eventPrefix, sentence] of [
    ['log_processing', 'log-processing-1', 'Log processing was canceled'],
    ['log_removal', 'log-removal-1', 'Service removal for steam in access.log was canceled']
  ]) {
    test(`a canceled ${type} run reads in ${locale}, not as the English sentence the server sends`, async () => {
      const localized = await loadLocalizedModules(locale);
      const entry = localized.NOTIFICATION_REGISTRY.find((candidate) => candidate.type === type);
      const { patches, dispatchDetail } = recordPatches(undefined);
      localized.buildCompleteHandler(
        entry,
        entry.complete,
        dispatchDetail
      )({
        operationId: eventPrefix,
        success: false,
        status: 'canceled',
        canceled: true,
        service: 'steam',
        message: sentence,
        stageKey: 'signalr.logRemoval.removing',
        context: { service: 'steam' }
      });
      const [{ patch }] = patches;
      const text = locales[locale].signalr.generic.canceled;
      assert.ok(text, `${locale}.json has signalr.generic.canceled`);
      assert.equal(patch.message, text);
      assert.equal(patch.error, undefined);
      assert.equal(patch.details.canceled, true);
    });
  }
}

test('a real terminal error wins over a success-worded stage key and required callbacks', () => {
  const { patches, dispatchDetail } = recordPatches(undefined);
  buildCompleteHandler(
    { type: 'cache_clearing' },
    {
      getSuccessMessage: () => 'Success sentence',
      getFailureMessage: () => 'Configured failure sentence'
    },
    dispatchDetail
  )({
    operationId: 'clear-1',
    success: false,
    error: 'The cache path cannot be removed',
    stageKey: 'signalr.cacheClear.complete'
  });
  assert.equal(patches[0].patch.message, 'signalr.generic.failedWithDetail');
  assert.equal(patches[0].patch.error, 'signalr.generic.failedWithDetail');
});

test('an optional terminal detail formatter can clear a completed counter', () => {
  const { patches, dispatchDetail } = recordPatches(undefined);
  buildCompleteHandler(
    { type: 'database_reset' },
    { getDetailMessage: () => undefined, getSuccessMessage: () => 'Reset complete' },
    dispatchDetail
  )({ operationId: 'reset-1', success: true });
  assert.ok('detailMessage' in patches[0].patch);
  assert.equal(patches[0].patch.detailMessage, undefined);
  assert.equal(patches[0].patch.message, 'Reset complete');
});

for (const configured of [false, true])
  test(`status completion uses the ${configured ? 'completion' : 'progress'} callback`, () => {
    const { patches, dispatchDetail } = recordPatches(undefined);
    const handle = buildProgressHandler(
      { type: 'database_reset' },
      {
        getMessage: () => 'Progress sentence',
        getProgress: () => 50,
        getStatus: (event) => event.status,
        ...(configured ? { getCompletedMessage: () => 'Complete sentence' } : {})
      },
      dispatchDetail
    );
    handle({ operationId: 'reset-1', status: 'running' });
    handle({ operationId: 'reset-1', status: 'completed' });
    assert.deepEqual(
      patches.map(({ source }) => source),
      ['event', 'completion']
    );
    assert.equal(patches[1].patch.message, configured ? 'Complete sentence' : 'Progress sentence');
  });

test('a prefill stage change keeps the line, and an eviction tick keeps its warning line', () => {
  const prefill = recordPatches(undefined);
  buildProgressHandler(
    { type: 'scheduled_prefill' },
    {
      getMessage: () => 'Steam: downloading',
      getProgress: (event) => event.percentComplete,
      getDetailMessage: () => '1 GB of 4 GB',
      getStatus: () => undefined,
      getDetails: (event) => ({ stage: event.stage })
    },
    prefill.dispatchDetail
  )({ operationId: 'p-1', stage: 'recovering' });
  assert.deepEqual(prefill.patches[0].patch, { details: { stage: 'recovering' } });

  const eviction = recordPatches(undefined);
  buildProgressHandler(
    { type: 'eviction_scan' },
    {
      getMessage: () => 'Scanning',
      getProgress: () => 40,
      getDetailMessage: () => undefined,
      getStatus: () => undefined
    },
    eviction.dispatchDetail
  )({ operationId: 'e-1' });
  assert.ok(!('detailMessage' in eviction.patches[0].patch));
});

for (const locale of ['en', 'zh']) {
  test(`a finished cache clear reads its key in ${locale}, never the server's sentence`, async () => {
    const localized = await loadLocalizedModules(locale);
    const sentences = locales[locale].signalr.cacheClear;
    for (const key of ['cleared', 'clearedAcross', 'completed']) {
      assert.ok(sentences[key], `${locale}.json has signalr.cacheClear.${key}`);
    }
    assert.equal(
      localized.formatCacheClearCompleteMessage({
        operationId: 'clear-1',
        success: true,
        stageKey: 'signalr.cacheClear.clearedAcross',
        context: { directories: 7, count: 2, datasources: 'steam, epic' },
        message: 'Successfully cleared 7 cache directories across 2 datasources (steam, epic)'
      }),
      sentences.clearedAcross
        .replace('{{directories}}', '7')
        .replace('{{count}}', '2')
        .replace('{{datasources}}', 'steam, epic')
    );
    assert.equal(
      localized.formatCacheClearCompleteMessage({
        operationId: 'clear-2',
        success: true,
        stageKey: 'signalr.cacheClear.completed',
        message: 'Cache clear completed'
      }),
      sentences.completed
    );
  });
}

for (const locale of ['en', 'zh']) {
  test(`a finished import reads its summary key in ${locale} with counts formatted like its detail line`, async () => {
    const localized = await loadLocalizedModules(locale);
    const sentence = locales[locale].management.database.import.completed;
    assert.ok(sentence, `${locale}.json has management.database.import.completed`);
    assert.equal(
      localized.formatDataImportCompleteMessage({
        operationId: 'import-1',
        success: true,
        stageKey: 'management.database.import.completed',
        message: 'Import completed: 12,345 imported, 0 skipped, 2 errors',
        recordsImported: 12345,
        recordsSkipped: 0,
        recordsErrors: 2
      }),
      sentence
        .replace('{{imported}}', (12345).toLocaleString())
        .replace('{{skipped}}', '0')
        .replace('{{errors}}', '2')
    );
  });
}

test('log processing recovery follows the canonical active datasource in both locales', async () => {
  for (const locale of ['en', 'zh']) {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'log_processing'
    );
    assert.ok(entry?.recovery?.kind === 'simple');

    const alpha = entry.recovery.createNotification({
      isProcessing: true,
      percentComplete: 20,
      mbProcessed: 1,
      mbTotal: 5,
      entriesProcessed: 3,
      totalLines: 0,
      operationId: 'logs-1',
      datasourceName: 'alpha'
    });
    assert.equal(alpha.details.datasourceName, 'alpha');
    assert.equal(
      alpha.message,
      locale === 'zh' ? 'alpha：处理中：1.0 MB / 5.0 MB' : 'alpha: Processing: 1.0 MB of 5.0 MB'
    );

    const beta = entry.recovery.createNotification({
      isProcessing: true,
      percentComplete: 40,
      mbProcessed: 2,
      mbTotal: 5,
      entriesProcessed: 6,
      totalLines: 0,
      operationId: 'logs-1',
      datasourceName: 'beta'
    });
    assert.equal(beta.details.datasourceName, 'beta');
    assert.match(beta.message, /^beta[:：]/);

    for (const datasourceName of [null, undefined]) {
      const betweenChildren = entry.recovery.createNotification({
        isProcessing: true,
        percentComplete: 50,
        mbProcessed: 2.5,
        mbTotal: 5,
        entriesProcessed: 8,
        totalLines: 0,
        operationId: 'logs-1',
        datasourceName
      });
      assert.equal(betweenChildren.details.datasourceName, undefined);
      assert.doesNotMatch(betweenChildren.message, /alpha|beta/);
      assert.equal(
        betweenChildren.message,
        locale === 'zh' ? '处理中: 2.5 MB / 5.0 MB' : 'Processing: 2.5 MB of 5.0 MB'
      );
    }

    assert.equal(
      entry.recovery.isProcessing({
        isProcessing: false,
        percentComplete: 100,
        mbProcessed: 5,
        mbTotal: 5,
        entriesProcessed: 12,
        totalLines: 0,
        datasourceName: null
      }),
      false
    );
  }
});

test("an eviction scan's one card shows the detection step, then the scan step, in the reader language", async () => {
  const expected = {
    en: {
      detecting: 'Running a full game detection in the background...',
      scanning: 'Scanning cache files...'
    },
    zh: {
      detecting: '正在后台运行完整的游戏检测...',
      scanning: '正在扫描缓存文件...'
    }
  };
  for (const locale of ['en', 'zh']) {
    const localized = await loadLocalizedModules(locale);
    const entry = localized.NOTIFICATION_REGISTRY.find(
      (candidate) => candidate.type === 'eviction_scan'
    );
    assert.ok(entry?.started && entry.progress && entry.recovery?.kind === 'simple');
    const { patches, dispatchDetail } = recordPatches(undefined);
    localized.buildStartedHandler(
      entry.started,
      dispatchDetail
    )({ operationId: 'e-1', stageKey: 'signalr.evictionScan.detectingGames' });
    const progress = localized.buildProgressHandler(entry, entry.progress, dispatchDetail);
    progress({
      operationId: 'e-1',
      status: 'running',
      percentComplete: 10,
      stageKey: 'signalr.evictionScan.detectingGames'
    });
    progress({
      operationId: 'e-1',
      status: 'running',
      percentComplete: 0,
      stageKey: 'signalr.evictionScan.scanning'
    });

    assert.deepEqual(
      patches.map(({ patch }) => patch.message),
      [expected[locale].detecting, expected[locale].detecting, expected[locale].scanning],
      locale
    );
    // A patch carries the line and progress only; the card's title comes from the run row's schedule key.
    for (const { patch } of patches) {
      assert.deepEqual(
        Object.keys(patch).filter((field) => !['message', 'progress', 'details'].includes(field)),
        [],
        locale
      );
    }

    // A reload during either step rebuilds the same line from the status response.
    for (const [stageKey, text] of [
      ['signalr.evictionScan.detectingGames', expected[locale].detecting],
      ['signalr.evictionScan.scanning', expected[locale].scanning]
    ]) {
      assert.equal(
        entry.recovery.createNotification({
          isProcessing: true,
          percentComplete: 5,
          stageKey,
          context: {},
          operationId: 'e-1'
        }).message,
        text,
        `${locale} ${stageKey}`
      );
    }
  }
});

test('cache clear live, recovered, and completed messages retain datasource scope', async () => {
  const localized = await loadLocalizedModules('en');
  const entry = localized.NOTIFICATION_REGISTRY.find(
    (candidate) => candidate.type === 'cache_clearing'
  );
  assert.ok(entry?.recovery?.kind === 'simple');

  const recovered = entry.recovery.createNotification({
    isProcessing: true,
    operations: [
      {
        operationId: 'cache-1',
        // The server sends the stage key in both fields (one value, the operation's message).
        stageKey: 'signalr.cacheClear.clearing',
        statusMessage: 'signalr.cacheClear.clearing',
        percentComplete: 25,
        filesDeleted: 3,
        directoriesProcessed: 4,
        bytesDeleted: 5,
        datasourceName: 'steam'
      }
    ]
  });
  assert.equal(recovered.details.datasourceName, 'steam');
  assert.equal(recovered.message, 'steam: Clearing cache...');

  // The live progress event carries a stage key once the clear has set one, and no message text.
  assert.equal(
    localized.formatCacheClearProgressMessage({
      stageKey: 'signalr.cacheClear.clearing',
      datasourceName: 'steam'
    }),
    'steam: Clearing cache...'
  );
  assert.equal(localized.formatCacheClearProgressMessage({}), 'Starting cache deletion...');

  const cleared = {
    success: true,
    stageKey: 'signalr.cacheClear.cleared',
    context: { directories: 3 },
    message: 'Successfully cleared 3 cache directories'
  };
  const success = entry.complete.getSuccessMessage(cleared, {
    details: { datasourceName: 'steam' }
  });
  assert.equal(success, 'steam: Successfully cleared 3 cache directories');
  assert.equal(
    entry.complete.getSuccessMessage(cleared, { details: {} }),
    'Successfully cleared 3 cache directories'
  );
});

test('a scheduled prefill line is its key translated with the values the server sent', async () => {
  const i18n = moduleUrl(`export default { t: (key, context = {}) => {
    if (key !== 'signalr.scheduledPrefill.runningWithCounts') return key;
    return 'Finished {{completed}} of {{total}}'.replace(/{{(\\w+)}}/g, (token, name) =>
      context[name] === undefined ? token : String(context[name]));
  } };`);
  const helpers = await import(
    await compileToUrl('../src/utils/stageKeyMessage.ts', { '@/i18n': i18n })
  );
  const source = parseSource(REGISTRY_PATH);
  const declaration = findSoleNode(
    source,
    'scheduledPrefillSentence',
    (node) => ts.isFunctionDeclaration(node) && node.name?.text === 'scheduledPrefillSentence'
  );
  const sentence = bindLifted(`(${declaration.getText(source)})`, helpers);
  assert.equal(
    sentence('signalr.scheduledPrefill.runningWithCounts', { completed: 2, total: 5 }),
    'Finished 2 of 5'
  );
  // No key: the caller's fallback key names the line instead of an empty card.
  assert.equal(
    sentence(undefined, { completed: 2, total: 5 }, 'signalr.scheduledPrefill.runningWithCounts'),
    'Finished 2 of 5'
  );
});

test('a terminal error that is a locale key is translated', async () => {
  const markingI18n = moduleUrl(`export default { t: (key) => 'T:' + key, exists: () => false };`);
  const constantsUrl = await compileToUrl('../src/contexts/notifications/constants.ts');
  const stageKeyUrl = await compileToUrl('../src/utils/stageKeyMessage.ts', {
    '@/i18n': markingI18n
  });
  const entriesUrl = await compileToUrl('../src/contexts/notifications/registryEntries.ts', {
    './constants': constantsUrl,
    '@utils/stageKeyMessage': stageKeyUrl,
    '@/i18n': markingI18n
  });
  const { errorOrStageKeyMessage } = await import(entriesUrl);
  const message = errorOrStageKeyMessage('signalr.depotMapping.failed');
  assert.equal(
    message({ error: 'signalr.depotMapping.skippedSteamUnreachable' }),
    'T:signalr.depotMapping.skippedSteamUnreachable'
  );
  assert.equal(message({ error: 'disk full' }), 'disk full');
});

test('a terminal error that is its own stage key reads with the values in its context', async () => {
  const zh = locales.zh.signalr.depotMapping;
  const messages = {
    'signalr.depotMapping.github.failed': zh.github.failed,
    'signalr.depotMapping.github.httpFailed': zh.github.httpFailed
  };
  const zhI18n = moduleUrl(`
    const messages = ${JSON.stringify(messages)};
    export default {
      exists: (key) => Object.hasOwn(messages, key),
      t: (key, context = {}) => (messages[key] ?? key).replace(/{{(\\w+)}}/g, (token, name) =>
        context[name] === undefined ? token : String(context[name]))
    };
  `);
  const constantsUrl = await compileToUrl('../src/contexts/notifications/constants.ts');
  const stageKeyUrl = await compileToUrl('../src/utils/stageKeyMessage.ts', { '@/i18n': zhI18n });
  const entriesUrl = await compileToUrl('../src/contexts/notifications/registryEntries.ts', {
    './constants': constantsUrl,
    '@utils/stageKeyMessage': stageKeyUrl,
    '@/i18n': zhI18n
  });
  const { errorOrStageKeyMessage } = await import(entriesUrl);
  const zhModules = await loadNotificationModules(zhI18n);
  const event = {
    operationId: 'github-1',
    success: false,
    error: 'signalr.depotMapping.github.httpFailed',
    stageKey: 'signalr.depotMapping.github.httpFailed',
    context: { errorDetail: '502', isReconnecting: false, reconnectAttempt: null }
  };
  const expected = zh.github.httpFailed.replace('{{errorDetail}}', '502');

  const { patches, dispatchDetail } = recordPatches(undefined);
  zhModules.buildCompleteHandler({ type: 'depot_mapping' }, {}, dispatchDetail)(event);
  assert.equal(patches[0].patch.message, expected);
  assert.equal(patches[0].patch.error, expected);
  const message = errorOrStageKeyMessage('signalr.depotMapping.failed');
  assert.equal(message(event), expected);
  for (const text of [patches[0].patch.message, message(event)]) {
    assert.match(text, /502/);
    assert.doesNotMatch(text, /\{\{/);
  }

  // github.failed carries no exception text even if a context value is present.
  const failedEvent = {
    operationId: 'github-2',
    success: false,
    error: 'signalr.depotMapping.github.failed',
    stageKey: 'signalr.depotMapping.github.failed',
    context: { errorDetail: 'reset', isReconnecting: false, reconnectAttempt: null }
  };
  const failedPatches = recordPatches(undefined);
  zhModules.buildCompleteHandler(
    { type: 'depot_mapping' },
    {},
    failedPatches.dispatchDetail
  )(failedEvent);
  assert.equal(failedPatches.patches[0].patch.message, zh.github.failed);
  assert.equal(failedPatches.patches[0].patch.error, zh.github.failed);
  assert.equal(message(failedEvent), zh.github.failed);
  for (const text of [failedPatches.patches[0].patch.message, message(failedEvent)]) {
    assert.doesNotMatch(text, /reset/);
    assert.doesNotMatch(text, /\{\{/);
  }

  // An error that is another key gets none of the event's values; plain text passes through.
  assert.equal(
    message({ ...event, error: 'signalr.depotMapping.github.failed' }),
    zh.github.failed
  );
  assert.equal(message({ ...event, error: 'disk full' }), 'disk full');
});

test('a skipped eviction scan keeps the reason whichever of its two terminal events arrives last', () => {
  const entry = modules.NOTIFICATION_REGISTRY.find(
    (candidate) => candidate.type === 'eviction_scan'
  );
  const reasonKey = 'management.schedules.runNowProgramMissing';
  // The scan's own emit says skipped with the generic skip key; the schedule's event carries the reason.
  const scanEmit = {
    success: true,
    operationId: 'E',
    stageKey: 'signalr.generic.skipped',
    processed: 0,
    evicted: 0,
    unEvicted: 0,
    error: null,
    context: { totalProcessed: 0, totalEvicted: 0, totalUnEvicted: 0 },
    canceled: false,
    skipped: true
  };
  const scheduleEmit = {
    operationId: 'E',
    success: true,
    stageKey: reasonKey,
    percentComplete: 0,
    error: null,
    context: null,
    canceled: false,
    status: 'skipped'
  };
  for (const [label, events] of [
    ['scan emit first', [scanEmit, scheduleEmit]],
    ['schedule event first', [scheduleEmit, scanEmit]]
  ]) {
    for (const rowFirst of [true, false]) {
      let state = pushRun(
        modules,
        modules.createRunStoreState(),
        operationRunRow('E', { status: 'running', scheduleKey: 'cacheReconciliation' })
      );
      const skippedRow = operationRunRow('E', {
        status: 'skipped',
        retained: true,
        scheduleKey: 'cacheReconciliation'
      });
      if (rowFirst) state = pushRun(modules, state, skippedRow);
      const handle = modules.buildCompleteHandler(
        entry,
        entry.complete,
        (operationId, build, source) => {
          state = modules.applyDetail(state, operationId, build, source, { requestSeq: 0 });
        }
      );
      for (const event of events) handle(event);
      if (!rowFirst) state = pushRun(modules, state, skippedRow);
      const cards = modules.deriveNotifications(state, []);
      assert.deepEqual(
        cards.map((card) => ({ status: card.status, message: card.message })),
        [{ status: 'skipped', message: reasonKey }],
        `${label}, skipped row ${rowFirst ? 'before' : 'after'} the events`
      );
    }
  }
});

test("a scheduled prefill's byte line carries the percent of those bytes in both locales", async () => {
  const key = 'management.schedules.services.scheduledPrefill.events.downloadedOfTotal';
  for (const [locale, expected] of [
    ['en', / of .+ \(30%\)$/],
    ['zh', /\/.+（30%）$/]
  ]) {
    const text =
      locales[locale].management.schedules.services.scheduledPrefill.events.downloadedOfTotal;
    const i18n = moduleUrl(`
      export default {
        exists: (key) => key === ${JSON.stringify(key)},
        t: (key, context = {}) => (key === ${JSON.stringify(key)} ? ${JSON.stringify(text)} : key)
          .replace(/{{(\\w+)}}/g, (token, name) => context[name] === undefined ? token : String(context[name]))
      };
    `);
    const { formatScheduledPrefillDetailMessage } = await loadNotificationModules(i18n);
    assert.match(
      formatScheduledPrefillDetailMessage({
        bytesDownloaded: 18_480_000_000,
        totalBytes: 59_800_000_000
      }),
      expected,
      locale
    );
  }
});

test('a Steam game removal names its app id in the starting and removed messages, in en and zh', () => {
  const values = { gameName: 'Portal 2', steamAppId: 620, files: 1, gb: 1, logEntries: 1 };
  for (const locale of ['en', 'zh']) {
    const gameRemove = locales[locale].signalr.gameRemove;
    for (const stage of ['starting', 'complete']) {
      const filled = gameRemove[stage].replace(/{{(\w+)}}/g, (token, name) =>
        values[name] === undefined ? token : String(values[name])
      );
      assert.ok(filled.includes('620'), `${locale} ${stage}: ${filled}`);
      assert.ok(!filled.includes('{{'), `${locale} ${stage}: ${filled}`);
    }
  }
});
