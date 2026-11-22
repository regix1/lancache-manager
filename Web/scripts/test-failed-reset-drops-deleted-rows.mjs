import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import { isDeepStrictEqual } from 'node:util';
import React from 'react';
import typescript from 'typescript';
import {
  eventHub,
  heldPage,
  hookStore,
  loadLifecycle,
  mountDownloadLabels,
  turn
} from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import {
  OPERATION,
  failReset,
  failedReset,
  rereadsAfter,
  signalRTypes,
  subscribes
} from './reset-readers.mjs';
import { normalizePath, repository, sourceFiles } from './source-contracts.mjs';
import {
  bindLifted,
  collectNodes,
  inert,
  liftConstArrow,
  loadThemeService,
  make,
  moduleUrl,
  ordersOf,
  parseSource,
  preferencesServiceUrl
} from './transpile-module.mjs';

/**
 * A database reset deletes the rows in one transaction and only after the commit sends
 * `EventsCleared`, `ClientGroupsCleared`, `PrefillCacheChanged` and `UserPreferencesReset`. When the
 * connection breaks after the server applied the commit, the rows are gone but the reset reports
 * failed, none of those events goes out, and `DatabaseResetComplete` says success false. Every open
 * page that learns about the delete only from those events, or only from a successful reset end,
 * keeps showing the deleted rows until a reload. The dashboard already reads its batch again on a
 * failed reset.
 *
 * Every shipped reader of those events is found from the source, and each one is driven through
 * what the server sends on that failed path: `DatabaseResetProgress` with status failed and the
 * reset's table keys in `resetTables`, then `DatabaseResetComplete` with success false. A page
 * reads again only when the failed reset covered its data, and does so quietly: the reset's own
 * failure is the one notification. A failed reset of other tables leaves the page alone.
 *
 * The readers that keep their own rows in a provider or hook are mounted, and a read the page
 * started just before the reset (it reads the rows from before the commit) answers before and after
 * the failure, in both orders. The large screens are driven the way their own tests drive them, by
 * lifting their subscribing effects out of the source.
 */

/** Sent only after the delete commits (`DatabaseService.cs:1194-1272`), or the reset's end event. */
const READ_AFTER_COMMIT = [
  'EventsCleared',
  'ClientGroupsCleared',
  'PrefillCacheChanged',
  'UserPreferencesReset',
  'DatabaseResetComplete'
];
const DASHBOARD = 'src/contexts/DashboardDataContext/index.tsx';
const COMPARE_CHART = 'src/components/features/dashboard/widgets/EventCompareChart.tsx';

const signedIn = {
  hasSession: true,
  authMode: 'authenticated',
  sessionId: 'admin-session',
  isLoading: false
};

const lanParty = {
  id: 7,
  name: 'LAN party',
  description: null,
  startTimeUtc: '2026-11-20T10:00:00Z',
  endTimeUtc: '2026-11-21T10:00:00Z',
  colorIndex: 1
};

const lounge = {
  id: 3,
  nickname: 'Lounge',
  description: null,
  separateMemberRows: false,
  createdAtUtc: '2026-11-01T10:00:00Z',
  updatedAtUtc: '2026-11-01T10:00:00Z',
  memberIps: ['10.0.0.5', '10.0.0.6']
};

/** The event picker and the active-event banner. */
const mountEvents = () => {
  const { hooks, draw, unmount } = hookStore();
  const socket = eventHub();
  let page;
  const timeFilter = {
    selectedEventIds: [],
    setSelectedEventIds: () => undefined,
    timeRange: 'live',
    setTimeRange: () => undefined
  };
  const Events = make(
    'src/contexts/EventContext.tsx',
    'EventProvider',
    withStubs('src/contexts/EventContext.tsx', {
      ...signalRTypes,
      React: { ...React, ...hooks },
      ...hooks,
      storage: { getItem: () => null, setItem: () => undefined, removeItem: () => undefined },
      getErrorMessage: (error) => error.message,
      ApiService: {
        getEvents: (...args) => page.held('getEvents')(...args),
        getActiveEvents: (...args) => page.held('getActiveEvents')(...args)
      },
      useAuth: () => signedIn,
      useSignalR: () => socket,
      useTimeFilter: () => timeFilter,
      useReconnectRefetch: () => undefined,
      pruneMissingEventIds: make(
        'src/contexts/TimeFilterContext.utils.ts',
        'pruneMissingEventIds',
        withStubs('src/contexts/TimeFilterContext.utils.ts', {})
      )
    })
  );
  const shown = () => draw(() => Events({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return {
    ...page,
    socket,
    before: () => [lanParty],
    after: () => [],
    changeBeforeReset: () => socket.deliver('EventUpdated', lanParty),
    rows: () => ({
      events: shown().events.map((event) => event.id),
      activeEvents: shown().activeEvents.map((event) => event.id)
    }),
    rowsBefore: { events: [7], activeEvents: [7] },
    rowsAfter: { events: [], activeEvents: [] },
    tables: ['Events'],
    elsewhere: ['UserPreferences']
  };
};

/** The nicknames on every client row and the Management > Clients group list. */
const mountClientGroups = () => {
  const { hooks, draw, unmount } = hookStore();
  const socket = eventHub();
  const fireNow = (fire) => fire();
  let page;
  const Groups = make(
    'src/contexts/ClientGroupContext.tsx',
    'ClientGroupProvider',
    withStubs('src/contexts/ClientGroupContext.tsx', {
      ...signalRTypes,
      React: { ...React, ...hooks },
      ...hooks,
      ApiService: { getClientGroups: (...args) => page.held('getClientGroups')(...args) },
      useAuth: () => signedIn,
      useMockMode: () => ({ mockMode: false }),
      useSignalR: () => socket,
      useReconnectRefetch: () => undefined,
      useTimeoutCallback: () => fireNow,
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      useLoadLifecycle: loadLifecycle(hooks)
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return {
    ...page,
    socket,
    before: () => [lounge],
    after: () => [],
    changeBeforeReset: () => socket.deliver('ClientGroupUpdated', { id: lounge.id }),
    rows: () => shown().clientGroups.map((group) => group.nickname),
    rowsBefore: ['Lounge'],
    rowsAfter: [],
    tables: ['ClientGroups'],
    elsewhere: ['Events']
  };
};

/** The event labels on the download rows. */
const mountEventLabels = () => {
  const socket = eventHub();
  const { shown, ...page } = mountDownloadLabels(socket, signalRTypes);
  const labelsOn = (events) => (read) =>
    Object.fromEntries(read.args[0].map((id) => [id, { events: events(id) }]));
  return {
    ...page,
    socket,
    before: labelsOn(() => [{ id: lanParty.id, name: lanParty.name, colorIndex: 1 }]),
    after: labelsOn(() => []),
    start: () => void shown().fetchAssociations([1]),
    // A row scrolled into view just before the reset asks for its labels.
    changeBeforeReset: () => void shown().fetchAssociations([2]),
    // Both rows draw again and ask for their labels, as rows do on every draw.
    redraw: () => void shown().fetchAssociations([1, 2]),
    rows: () =>
      [1, 2].map((id) =>
        shown()
          .getAssociations(id)
          .events.map((event) => event.id)
      ),
    rowsBefore: [[7], []],
    rowsAfter: [[], []],
    // The rows read their labels again when this number moves.
    asksAgain: () => shown().refreshVersion,
    tables: ['Events'],
    elsewhere: ['ClientGroups']
  };
};

/** The client addresses the Management > Clients pickers offer. */
const mountKnownClientIps = () => {
  const { hooks, draw, unmount } = hookStore();
  const socket = eventHub();
  const fireNow = (fire) => fire();
  const notifyError = () => undefined;
  const translation = { t: (key) => key };
  let page;
  const useKnownClientIps = make(
    'src/hooks/useKnownClientIps.ts',
    'useKnownClientIps',
    withStubs('src/hooks/useKnownClientIps.ts', {
      ...signalRTypes,
      ...hooks,
      ApiService: { getClientStats: (...args) => page.held('getClientStats')(...args) },
      useAuth: () => signedIn,
      useSignalR: () => socket,
      useErrorHandler: () => ({ notifyError }),
      useTranslation: () => translation,
      useReconnectRefetch: () => undefined,
      useTimeoutCallback: () => fireNow,
      useLoadLifecycle: loadLifecycle(hooks)
    })
  );
  const shown = () => draw(() => useKnownClientIps());
  page = heldPage(shown, unmount);
  return {
    ...page,
    socket,
    // The group folds both members into one row; with the group deleted each has its own.
    before: () => [{ clientIp: '10.0.0.5' }],
    after: () => [{ clientIp: '10.0.0.5' }, { clientIp: '10.0.0.6' }],
    changeBeforeReset: () => socket.deliver('ClientGroupUpdated', { id: lounge.id }),
    rows: () => shown().clientIps,
    rowsBefore: ['10.0.0.5'],
    rowsAfter: ['10.0.0.5', '10.0.0.6'],
    tables: ['ClientGroups'],
    elsewhere: ['UserPreferences']
  };
};

const OLD_READ_ANSWERS = 'the read started before the reset answers';
const RESET_FAILS = 'the reset reports failed';

/**
 * What each order of the failed reset leaves on one mounted page, once every read the page sends
 * after it is answered with the rows the reset left.
 *
 * @param {string} reader The page, for the message.
 * @param {() => object} mount Mounts the page.
 * @returns {Promise<string[]>} One line per order that leaves the page showing other rows.
 */
const rowsAfterFailedReset = async (reader, mount) => {
  const stale = [];
  for (const order of ordersOf([OLD_READ_ANSWERS, RESET_FAILS])) {
    const page = mount();
    page.drawOnce();
    page.start?.();
    await page.settle();
    for (const read of page.reads.splice(0)) read.resolve(page.before(read));
    await page.settle();
    assert.deepEqual(page.rows(), page.rowsBefore, `${reader}: the first load shows no rows`);

    page.changeBeforeReset();
    await page.settle();
    const oldReads = page.reads.splice(0);
    assert.ok(oldReads.length > 0, `${reader}: the change before the reset sent no read`);

    for (const step of order) {
      if (step === OLD_READ_ANSWERS) for (const read of oldReads) read.resolve(page.before(read));
      else failReset(page.socket, page.tables);
      await page.settle();
    }
    page.redraw?.();
    for (let round = 0; round < 4 && page.reads.length > 0; round += 1) {
      for (const read of page.reads.splice(0)) read.resolve(page.after(read));
      await page.settle();
    }

    const rows = page.rows();
    if (!isDeepStrictEqual(rows, page.rowsAfter))
      stale.push(
        `${reader} (${order.join(', then ')}) still shows ${JSON.stringify(rows)} where the server ` +
          `now holds ${JSON.stringify(page.rowsAfter)}`
      );
    page.unmount();
  }
  return stale;
};

/**
 * A failed reset of other tables leaves a mounted page alone: it reads nothing again, asks its rows
 * to read nothing again, and keeps the rows it showed.
 *
 * @param {string} reader The page, for the message.
 * @param {() => object} mount Mounts the page.
 * @returns {Promise<string[]>} One line when the page read again anyway.
 */
const quietAfterOtherTablesFail = async (reader, mount) => {
  const page = mount();
  page.drawOnce();
  page.start?.();
  await page.settle();
  for (const read of page.reads.splice(0)) read.resolve(page.before(read));
  await page.settle();
  assert.deepEqual(page.rows(), page.rowsBefore, `${reader}: the first load shows no rows`);
  const askedBefore = page.asksAgain?.();

  failReset(page.socket, page.elsewhere);
  await page.settle();

  const sent = page.reads.map((read) => read.api);
  const asked = page.asksAgain?.() !== askedBefore;
  const rows = page.rows();
  page.unmount();
  return sent.length === 0 && !asked && isDeepStrictEqual(rows, page.rowsBefore)
    ? []
    : [
        `${reader} reacted to a failed reset of ${page.elsewhere.join(', ')}, which holds none of ` +
          `its rows (it sent ${JSON.stringify(sent)}${asked ? ' and asked its rows to read again' : ''}, ` +
          `and shows ${JSON.stringify(rows)})`
      ];
};

/** Both directions for one mounted page. */
const mountedReader = (reader, mount) => async () => [
  ...(await rowsAfterFailedReset(reader, mount)),
  ...(await quietAfterOtherTablesFail(reader, mount))
];

/** The dashboard's own reset handler, which the finding names as the one that already reads again. */
const dashboardReadsAgain = () => {
  const asked = [];
  const handler = bindLifted(liftConstArrow(DASHBOARD, 'handleDatabaseResetProgress'), {
    fetchAllData: (options) => {
      asked.push(options);
      return Promise.resolve();
    },
    clearDetectionState: () => undefined,
    appliedRangeKeyRef: { current: 'live' },
    setDataStale: () => undefined,
    setServiceStats: () => undefined,
    setClientStats: () => undefined,
    setLatestDownloads: () => undefined,
    setDownloadTotals: () => undefined,
    setFilteredDownloadTotals: () => undefined,
    setServiceOptions: () => undefined,
    setClientOptions: () => undefined
  });
  handler(failedReset(['Downloads'])[0][1]);
  return asked.some((options) => options?.forceRefresh === true)
    ? []
    : ['the dashboard does not read its batch again after a failed reset of the downloads'];
};

/**
 * A screen driven by its lifted effects: the event it already reads again on must reach a reread
 * here (or the check could not see one), and the failed reset must reach one too.
 */
const screenReadsAgain = async (reader, screen) => {
  const known = await rereadsAfter(screen, (socket) => socket.deliver(...screen.rereadsOn));
  assert.ok(
    known.asked.length > 0,
    `${reader}: ${screen.rereadsOn[0]} reached none of ${screen.rereads.join(', ')}; threw: ${known.threw.join(' | ')}`
  );
  const wrong = [];
  const covered = await rereadsAfter(screen, (socket) => failReset(socket, screen.tables));
  if (covered.asked.length === 0)
    wrong.push(
      `${reader}: nothing is read again after a failed reset of ${screen.tables.join(', ')}, so ` +
        `the deleted rows stay on screen` +
        (covered.threw.length > 0 ? ` (its effects threw: ${covered.threw.join(' | ')})` : '')
    );
  const elsewhere = await rereadsAfter(screen, (socket) => failReset(socket, screen.elsewhere));
  if (elsewhere.asked.length > 0)
    wrong.push(
      `${reader} read again (${elsewhere.asked.join(', ')}) after a failed reset of ` +
        `${screen.elsewhere.join(', ')}, which holds none of its rows`
    );
  return wrong;
};

const SCREENS = {
  'src/components/features/management/game-detection/GameCacheDetector.tsx': [
    'Management > Game detection',
    {
      values: {
        mockMode: false,
        loading: false,
        scanType: null,
        isSkippedRun: () => false,
        refreshSetupStatus: () => undefined
      },
      rereads: ['syncCachedDetection', 'scheduleCachedDetectionSync', 'setInitialLoadRetry'],
      rereadsOn: ['GameDetectionComplete', { operationId: OPERATION, success: true }],
      tables: ['CachedGameDetections'],
      elsewhere: ['UserPreferences']
    }
  ],
  'src/components/features/prefill/PrefillPanel.tsx': [
    'the prefill game picker',
    {
      values: {},
      rereads: ['reloadGamesOnce'],
      rereadsOn: ['PrefillCacheChanged', undefined],
      tables: ['PrefillCachedApps'],
      elsewhere: ['Events']
    }
  ],
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx':
    [
      'the scheduled prefill game picker',
      {
        values: { gameSelectionRef: { current: { serviceKey: 'steam', sessionId: 'session-a' } } },
        rereads: ['loadGameSelection'],
        rereadsOn: ['PrefillCacheChanged', undefined],
        tables: ['PrefillCachedDepots'],
        elsewhere: ['Events']
      }
    ],
  [COMPARE_CHART]: [
    'the event comparison chart',
    {
      values: { scheduleReload: (fire) => fire() },
      rereads: ['reload'],
      rereadsOn: ['EventsCleared', {}],
      tables: ['Events'],
      elsewhere: ['ClientGroups']
    }
  ],
  'src/contexts/SessionPreferencesContext.tsx': [
    'the session preference badges',
    {
      values: {
        isAdmin: true,
        getCurrentSessionId: () => 'session-a',
        loadedIds: { current: new Set() },
        failedIds: { current: new Set() },
        initialLoadDone: { current: true }
      },
      rereads: ['loadSessionPreferences'],
      rereadsOn: ['UserPreferencesReset', {}],
      tables: ['UserPreferences'],
      elsewhere: ['Events']
    }
  ],
  'src/components/features/user/SessionPreferences.tsx': [
    'the session preference pane',
    {
      values: { session: { id: 'session-a' } },
      rereads: ['reloadPrefs'],
      rereadsOn: ['UserPreferencesReset', {}],
      tables: ['UserPreferences'],
      elsewhere: ['Events']
    }
  ],
  'src/components/features/user/useUserSessions.ts': [
    'the Users page session list',
    {
      values: {},
      rereads: ['loadSessions'],
      rereadsOn: ['UserPreferencesReset', {}],
      tables: ['UserPreferences'],
      elsewhere: ['Events']
    }
  ]
};

/** How long the theme service ignores a second preference reset after one (`theme.service.ts`). */
const THEME_RESET_HOLD_MS = 1100;

/**
 * Every window's own preferences: the preference service wired to the socket at start (`App.tsx`)
 * and the theme service that reloads them, sharing one window. What the window sees is the read of
 * `/api/user-preferences` and any toast.
 */
const windowPreferencesAfterFailedReset = async () => {
  // The shipped constants read the build's environment, so both services get one module whose
  // event names are their own keys: whatever name either service uses, the other hears it.
  const constants = moduleUrl(
    `export const API_BASE = '/api';
     export const APP_EVENTS = new Proxy({}, { get: (_target, key) => String(key) });`
  );
  const sharedConstants = { '../utils/constants': constants, '@utils/constants': constants };
  const preferencesUrl = await preferencesServiceUrl(sharedConstants);
  const { default: preferences } = await import(preferencesUrl);
  const theme = await loadThemeService({
    ...sharedConstants,
    './preferences.service': preferencesUrl
  });
  const { APP_EVENTS } = await import(constants);
  const shipped = {
    window: globalThis.window,
    document: globalThis.document,
    fetch: globalThis.fetch
  };
  const events = new EventTarget();
  const dispatched = [];
  const reads = [];
  const windowEvents = {
    addEventListener: events.addEventListener.bind(events),
    removeEventListener: events.removeEventListener.bind(events),
    dispatchEvent: (event) => {
      dispatched.push(event.type);
      return events.dispatchEvent(event);
    }
  };
  const elsewhere = inert();
  globalThis.window = new Proxy(windowEvents, {
    get: (target, key) => (key in target ? target[key] : elsewhere[key])
  });
  globalThis.document = inert();
  globalThis.fetch = async (url, options) => {
    if (String(url).endsWith('/user-preferences') && (options?.method ?? 'GET') === 'GET')
      reads.push(String(url));
    return { ok: true, status: 200, json: async () => ({}), text: async () => '' };
  };
  const seenAfter = async (send) => {
    dispatched.length = 0;
    reads.length = 0;
    const socket = eventHub();
    const stop = preferences.setupSignalRListener(socket);
    send(socket);
    for (let step = 0; step < 10; step += 1) await turn();
    stop();
    const seen = {
      reads: reads.length,
      toasts: dispatched.filter((type) => type === APP_EVENTS.SHOW_TOAST).length
    };
    await new Promise((resolve) => setTimeout(resolve, THEME_RESET_HOLD_MS));
    return seen;
  };
  try {
    theme.setupPreferenceListeners();
    const finished = await seenAfter((socket) => socket.deliver('UserPreferencesReset', {}));
    assert.ok(
      finished.reads > 0 && finished.toasts > 0,
      `a finished preferences reset should read the preferences and show its notice here, or this ` +
        `check cannot see either (reads ${finished.reads}, toasts ${finished.toasts})`
    );
    const wrong = [];
    const covered = await seenAfter((socket) => failReset(socket, ['UserPreferences']));
    if (covered.reads === 0)
      wrong.push(
        "the window's preferences are not read again after a failed reset of UserPreferences"
      );
    if (covered.toasts > 0)
      wrong.push(
        `a failed reset of UserPreferences shows ${covered.toasts} more notification(s) beside its ` +
          `own failure`
      );
    const other = await seenAfter((socket) => failReset(socket, ['Events']));
    if (other.reads > 0 || other.toasts > 0)
      wrong.push(
        `a failed reset of Events, which holds no preferences, read the window's preferences ` +
          `${other.reads} time(s) and showed ${other.toasts} more notification(s)`
      );
    return wrong;
  } finally {
    globalThis.window = shipped.window;
    globalThis.document = shipped.document;
    globalThis.fetch = shipped.fetch;
  }
};

const CHECKS = {
  ...Object.fromEntries(
    Object.entries(SCREENS).map(([file, [reader, screen]]) => [
      file,
      () => screenReadsAgain(reader, { file, ...screen })
    ])
  ),
  'src/services/preferences.service.ts': windowPreferencesAfterFailedReset,
  'src/contexts/EventContext.tsx': mountedReader('the event list', mountEvents),
  'src/contexts/ClientGroupContext.tsx': mountedReader(
    'the client nickname list',
    mountClientGroups
  ),
  'src/contexts/DownloadAssociationsContext.tsx': mountedReader(
    'the event labels on download rows',
    mountEventLabels
  ),
  'src/hooks/useKnownClientIps.ts': mountedReader(
    'the client address pickers',
    mountKnownClientIps
  ),
  [DASHBOARD]: dashboardReadsAgain
};

/** Every shipped Web file that subscribes to the socket and names one of `READ_AFTER_COMMIT`. */
const readersAfterCommit = () => {
  const webRoot = `${normalizePath(path.join(repository, 'Web'))}/`;
  return sourceFiles()
    .map(({ file, text }) => ({ file: normalizePath(file), text }))
    .filter(({ file }) => file.startsWith(`${webRoot}src/`))
    .filter(({ text }) => READ_AFTER_COMMIT.some((name) => text.includes(name)))
    .map(({ file }) => file.slice(webRoot.length))
    .filter((file) => {
      const source = parseSource(file);
      const names = collectNodes(
        source,
        (node) =>
          (typescript.isStringLiteral(node) || typescript.isIdentifier(node)) &&
          READ_AFTER_COMMIT.includes(node.text)
      );
      return collectNodes(source, subscribes(source)).length > 0 && names.length > 0;
    });
};

test('after a reset that deleted the rows but reported failed, no open page keeps showing them', async () => {
  const readers = readersAfterCommit();
  assert.ok(readers.length > 0, 'no reader of an event the reset sends after its commit was found');
  const unchecked = readers.filter((file) => !(file in CHECKS));
  assert.deepEqual(
    unchecked,
    [],
    `a reader of an event the reset sends after its commit has no check`
  );

  const consoleError = console.error;
  console.error = () => undefined;
  const stale = [];
  try {
    for (const file of readers) stale.push(...(await CHECKS[file]()));
  } finally {
    console.error = consoleError;
  }

  assert.deepEqual(
    stale,
    [],
    `after a failed reset whose delete was committed, these pages do not follow the reset's table list: ${stale.join('; ')}`
  );
});
