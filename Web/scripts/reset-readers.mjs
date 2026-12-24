import React from 'react';
import typescript from 'typescript';
import { eventHub, heldPage, hookStore, loadLifecycle, turn } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, collectNodes, compileTree, make, parseSource } from './transpile-module.mjs';

/**
 * What a database reset sends a page, and a screen's own socket subscriptions lifted out of its
 * source, so a test sends a screen the reset's events and reads which of its lists it read again.
 * Moved unchanged from `test-failed-reset-drops-deleted-rows.mjs`; `finishReset` and `completed`
 * from `test-reset-rereads-sessions-scans-and-runs.mjs`.
 */

export const OPERATION = '7d4e2b1a-0c3f-4a8e-9b6d-5f1e2a3c4b5d';
const FAILURE = 'Exception while reading from stream';

/**
 * The two events the server sends, in its order, when the commit's reply never arrives. The failed
 * progress report names the tables the reset covered (`resetTables`), so a page rereads only when
 * its own data was in the reset.
 */
export const failedReset = (resetTables) => [
  [
    'DatabaseResetProgress',
    {
      operationId: OPERATION,
      isProcessing: false,
      percentComplete: 95,
      status: 'failed',
      stageKey: 'signalr.dbReset.failed',
      message: `Database reset failed: ${FAILURE}`,
      context: { errorDetail: FAILURE },
      resetTables
    }
  ],
  [
    'DatabaseResetComplete',
    {
      operationId: OPERATION,
      success: false,
      stageKey: 'signalr.dbReset.failed',
      status: 'failed',
      canceled: false,
      error: 'signalr.dbReset.failed',
      context: { errorDetail: FAILURE }
    }
  ]
];

export const failReset = (socket, resetTables) => {
  for (const [name, sent] of failedReset(resetTables)) socket.deliver(name, sent);
};

/** The completed progress report a finished reset sends last (`DatabaseService.cs`). */
export const completed = {
  operationId: OPERATION,
  isProcessing: false,
  percentComplete: 100,
  status: 'completed',
  stageKey: 'signalr.dbReset.complete',
  context: { persistentLoginFailures: [] },
  resetTables: null
};

/**
 * What the server sends when a reset finishes (`DatabaseService.ExecuteDatabaseResetAsync`): the completed
 * progress report, which names no tables, then the reset's end.
 */
export const finishReset = (socket) => {
  socket.deliver('DatabaseResetProgress', completed);
  socket.deliver('DatabaseResetComplete', {
    operationId: OPERATION,
    success: true,
    stageKey: 'signalr.dbReset.complete',
    status: 'completed',
    canceled: false
  });
};

const APP_SHELL = 'src/components/AppProviders.tsx';

/**
 * The image cache provider just mounted, with its reset-status read held. Moved from
 * `test-banner-reset-flag-survives-reload.mjs`; `auth` is the session the page signed in as, and
 * `requested` lists every URL the provider fetched.
 */
export const mountImageCache = (auth = { authMode: 'authenticated', isLoading: false }) => {
  const { hooks, draw } = hookStore();
  const socket = eventHub();
  const resetStatus = deferred();
  const requested = [];
  const ImageCache = make(
    APP_SHELL,
    'ImageCacheProvider',
    withStubs(APP_SHELL, {
      React: { ...React, ...hooks },
      ...hooks,
      useSignalR: () => socket,
      useReconnectRefetch: () => undefined,
      useAuth: () => auth,
      failedResetIncludes: () => false,
      ApiService: {
        getImageCacheVersion: async () => 0,
        getFetchOptions: () => ({}),
        handleResponse: async (response) => response.json()
      },
      API_BASE: '/api',
      fetch: (url) => {
        requested.push(url);
        return url === '/api/database/reset-status' ? resetStatus.promise : undefined;
      },
      ImageCacheContext: { Provider: 'ImageCacheProvider' },
      ImageInvalidateContext: { Provider: 'ImageInvalidateProvider' }
    })
  );
  const version = () => draw(() => ImageCache({ children: null })).props.value;
  return { socket, resetStatus, version, requested };
};

/** The exports of the SignalR types file, bound as they ship so a reader's own reset check runs. */
export const signalRTypes = await import(
  await compileTree('../src/contexts/SignalRContext/types.ts')
);

const { parseUtcDate } = await import(await compileTree('../src/utils/timezone.ts'));
const { filterActiveEvents } = await import(await compileTree('../src/utils/eventUtils.ts'));

/**
 * A signed-in account and one client group, and the client group list mounted for that account.
 * Moved unchanged from `test-failed-reset-drops-deleted-rows.mjs`.
 */
export const signedIn = {
  hasSession: true,
  authMode: 'authenticated',
  sessionId: 'admin-session',
  isLoading: false
};

export const lounge = {
  id: 3,
  nickname: 'Lounge',
  description: null,
  separateMemberRows: false,
  createdAtUtc: '2026-11-01T10:00:00Z',
  updatedAtUtc: '2026-11-01T10:00:00Z',
  memberIps: ['10.0.0.5', '10.0.0.6']
};

/** The nicknames on every client row and the Management > Clients group list. */
export const mountClientGroups = () => {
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
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: false } }),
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

/**
 * One event, running now, and the event list provider mounted for a signed-in account. Moved from
 * `test-failed-reset-drops-deleted-rows.mjs`; `bindings` was added: it gets the mount's own hooks
 * and returns imported names to bind beyond the mount's own, so a hook can run on that store.
 */
export const lanParty = {
  id: 7,
  name: 'LAN party',
  description: null,
  startTimeUtc: '2026-11-20T10:00:00Z',
  endTimeUtc: new Date(Date.now() + 86_400_000).toISOString(),
  colorIndex: 1
};

/** The event picker and the active-event banner. */
export const mountEvents = (bindings = () => ({})) => {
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
      parseUtcDate,
      filterActiveEvents,
      pruneMissingEventIds: make(
        'src/contexts/TimeFilterContext.utils.ts',
        'pruneMissingEventIds',
        withStubs('src/contexts/TimeFilterContext.utils.ts', {})
      ),
      ...bindings(hooks)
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

/** The calls that add a handler to the socket, under the names the screens give them. */
const SUBSCRIBE_CALLS = ['on', 'onSignalR'];

export const subscribes = (source) => (node) => {
  if (!typescript.isCallExpression(node)) return false;
  const callee = typescript.isPropertyAccessExpression(node.expression)
    ? node.expression.name.text
    : node.expression.getText(source);
  return SUBSCRIBE_CALLS.includes(callee);
};

/** Source text of every `useEffect` arrow in `file` that adds a handler to the socket. */
const subscribingEffects = (file) => {
  const source = parseSource(file);
  return collectNodes(
    source,
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(source) === 'useEffect' &&
      node.arguments.length > 0 &&
      typescript.isArrowFunction(node.arguments[0])
  )
    .map((node) => node.arguments[0])
    .filter((effect) => collectNodes(effect, subscribes(source)).length > 0)
    .map((effect) => effect.getText(source));
};

/**
 * Lifts code out of a screen with `bindings` bound by name. A free name the bindings leave out reads
 * the screen's own declaration of it when that is a callback or a literal, so a handler a fix adds
 * runs through the screen's own helpers; any other name reads a function that does nothing.
 */
const screenClosure = (file, bindings) => {
  const source = parseSource(file);
  const lift = (text) => bindLifted(text, bindings, {}, resolve);
  const resolve = (name) => {
    const found = collectNodes(
      source,
      (node) =>
        typescript.isVariableDeclaration(node) &&
        typescript.isIdentifier(node.name) &&
        node.name.text === name &&
        node.initializer !== undefined
    );
    if (found.length === 1) {
      let initializer = found[0].initializer;
      if (typescript.isAsExpression(initializer)) initializer = initializer.expression;
      if (
        typescript.isCallExpression(initializer) &&
        initializer.expression.getText(source) === 'useCallback'
      )
        initializer = initializer.arguments[0];
      if (typescript.isArrowFunction(initializer) || typescript.isFunctionExpression(initializer))
        return lift(initializer.getText(source));
      if (
        typescript.isArrayLiteralExpression(initializer) ||
        typescript.isObjectLiteralExpression(initializer) ||
        typescript.isStringLiteral(initializer) ||
        typescript.isNumericLiteral(initializer)
      )
        return lift(`() => (${initializer.getText(source)})`)();
    }
    return () => undefined;
  };
  return lift;
};

/**
 * Runs every subscribing effect of a screen, sends it events, and returns which of its rereads
 * (the calls that read its list from the server) ran.
 *
 * @param {object} screen `file`, the `values` its effects read, and the names of its `rereads`.
 * @param {(socket: object) => void} send Sends the events.
 * @returns {Promise<{ asked: string[], threw: string[] }>} The rereads that ran, and any throw.
 */
export const rereadsAfter = async ({ file, values, rereads }, send) => {
  const socket = eventHub();
  const asked = [];
  const bindings = {
    on: socket.on,
    off: socket.off,
    onSignalR: socket.on,
    offSignalR: socket.off,
    signalR: socket,
    ...signalRTypes,
    ...values,
    ...Object.fromEntries(
      rereads.map((name) => [
        name,
        () => {
          asked.push(name);
          return Promise.resolve();
        }
      ])
    )
  };
  const lift = screenClosure(file, bindings);
  const cleanups = [];
  const threw = [];
  for (const effect of subscribingEffects(file)) {
    try {
      cleanups.push(lift(effect)());
    } catch (error) {
      threw.push(error.message);
    }
  }
  // An effect may read once as it mounts; only what the sent events cause counts.
  asked.length = 0;
  try {
    send(socket);
  } catch (error) {
    threw.push(error.message);
  }
  for (let step = 0; step < 4; step += 1) await turn();
  const seen = [...asked];
  for (const cleanup of cleanups) if (typeof cleanup === 'function') cleanup();
  return { asked: seen, threw };
};
