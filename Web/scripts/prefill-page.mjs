import { createComponent, eventHub, reactUrl, turn } from './component-hooks.mjs';
import { answers } from './tab-page.mjs';
import { compileTree, fakeHub, moduleUrl, server } from './transpile-module.mjs';

/**
 * The Prefill page hook, the shipped `usePrefillSignalR` with its real event handlers, compiled on
 * the shared hook runtime and mounted on a stand-in hub. The hub client builds every connection
 * through the `build()` of the server a test mounts the page on: `hubServer` below (connections the
 * test drops, restores and closes), or a test's own `{ build: () => hub }`. The session store is
 * backed by a map. The Activity Log stands in for `PrefillContext`: `addLog` appends a line and
 * saves the log under `prefill_activity_log`, and `clearAllPrefillStorage` removes the stored keys
 * and empties the log (`clearAllPrefillStorage` in `PrefillContext.tsx`).
 */

const PREFILL_HOOK = '../src/components/features/prefill/hooks/usePrefillSignalR.ts';
/** The storage key `PrefillContext` saves the Activity Log under. */
export const ACTIVITY_LOG_KEY = 'prefill_activity_log';
/** How long the page waits before it builds a connection the server closed again. */
export const REBUILD_AFTER_MS = 10_000;

/** A session the server holds, with id `id` and status `status`. */
export const sessionNamed = (id, status) => ({
  id,
  userId: 'guest',
  containerId: 'container',
  containerName: 'prefill-steam',
  status,
  createdAt: '2026-11-21T10:00:00Z',
  expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
  authState: 'NotAuthenticated'
});

export const SESSION_ID = 'session-steam-1';

/** A signed-in Steam session the hub lists, with no run going. */
export const session = () => ({
  ...sessionNamed(SESSION_ID, 'Active'),
  authState: 'Authenticated',
  loginAttempt: 1,
  features: ['concurrentPrefill', 'operationProgress', 'targetedCancel', 'runList'],
  maxConcurrentRuns: 2,
  activeRunCount: 0,
  recovering: false,
  daemonInstanceId: 'd1',
  runs: []
});

/** The page's API answers, with the Steam prefill switched on. */
export const prefillAnswers = () => {
  const base = answers();
  return {
    ...base,
    '/api/auth/status': {
      ...base['/api/auth/status'],
      prefillEnabled: true,
      steamPrefillEnabled: true
    },
    '/api/system/permissions': {
      logs: { readOnly: false, exists: true, writable: true, path: '/logs' },
      cache: { readOnly: false, exists: true, writable: true, path: '/cache' },
      dockerSocket: { available: true }
    },
    '/api/system/prefill-defaults': {
      operatingSystems: ['windows'],
      maxConcurrency: 'auto',
      maxThreadLimit: null,
      autoMaxConcurrency: 8
    },
    [`/api/steam-daemon/sessions/${SESSION_ID}/games`]: []
  };
};

export const RUN_ID = 'run-1';

export const runningRun = () => ({
  runId: RUN_ID,
  sessionId: SESSION_ID,
  daemonInstanceId: 'daemon',
  options: {
    appIds: ['10'],
    selection: 'selected',
    operatingSystems: ['windows'],
    force: false,
    maxConcurrency: 4
  },
  snapshot: {
    operationId: RUN_ID,
    daemonInstanceId: 'daemon',
    sequence: 1,
    startedAt: '2026-09-12T10:00:00Z',
    updatedAt: '2026-09-12T10:01:00Z',
    state: 'downloading',
    totalApps: 3,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    canceledApps: 0,
    skippedApps: 0,
    bytesTransferred: 12,
    selectionResolved: true
  },
  recovering: false,
  cancelRequested: false,
  historyIncomplete: false
});

export const runningSession = () => ({
  ...sessionNamed(SESSION_ID, 'Active'),
  userId: 'admin',
  createdAt: '2026-09-12T09:00:00Z',
  authState: 'Authenticated',
  loginAttempt: 1,
  daemonInstanceId: 'daemon',
  features: [
    'concurrentPrefill',
    'operationProgress',
    'targetedCancel',
    'inlineSelection',
    'activeOperations'
  ],
  maxConcurrentRuns: 3,
  runs: [runningRun()]
});

export const prefillSessionAnswers = () => ({
  ...answers(),
  '/api/prefill-admin/sessions': { sessions: [], totalCount: 0, page: 1, pageSize: 20 },
  '/api/prefill-admin/bans': [],
  '/api/system/prefill/persistent/list': [],
  '/api/system/schedules/scheduledPrefill/config': {
    version: 6,
    steam: { schedules: [] },
    epic: { schedules: [] },
    xbox: { schedules: [] },
    battleNet: { schedules: [] },
    riot: { schedules: [] }
  }
});

/**
 * `serve` (by default `server(prefillAnswers())`), and a faked Steam prefill hub that answers each
 * call `results` names (by default it lists the session) and every other call with nothing. The
 * hub is faked from the page's first request, its document, because `openTab` loads the page
 * before it returns and the hub connects before then.
 */
export const steamHubRoute = (
  serve = server(prefillAnswers()),
  results = { GetMySessions: [session()] }
) => {
  const routed = new WeakSet();
  return async (route) => {
    const page = route.request().frame().page();
    if (!routed.has(page)) {
      routed.add(page);
      await fakeHub(page, 'steam-daemon', results);
    }
    return serve(route);
  };
};

const aliases = {
  react: reactUrl,
  '@microsoft/signalr': moduleUrl(`
    export class HubConnectionBuilder {
      withUrl() { return this; }
      withAutomaticReconnect() { return this; }
      configureLogging() { return this; }
      build() { return globalThis.prefillHubServer.build(); }
    }
    export const HubConnectionState = { Connected: 'Connected' };
    export const LogLevel = { Information: 2 };
  `),
  '@/i18n': moduleUrl('export default { t: (key) => key };'),
  '@utils/error': moduleUrl(
    'export const getErrorMessage = (error) => (error instanceof Error ? error.message : String(error));'
  ),
  '@utils/storage': moduleUrl(`
    export const sessionStore = {
      getItem: (key) => globalThis.prefillPageStorage.get(key) ?? null,
      setItem: (key, value) => globalThis.prefillPageStorage.set(key, value),
      removeItem: (key) => globalThis.prefillPageStorage.delete(key)
    };
  `),
  '@hooks/useErrorHandler': moduleUrl(
    'export const useErrorHandler = () => ({ notifyError: () => undefined });'
  ),
  '../types': moduleUrl('export const formatTimeRemaining = (seconds) => `${seconds} s`;'),
  './prefillServiceConfig': moduleUrl(
    "export const prefillServiceConfig = () => ({ serviceNameKey: 'steam' });"
  )
};
const { usePrefillSignalR } = await import(await compileTree(PREFILL_HOOK, aliases));

/**
 * The server side of the hub: the sessions it lists, the answer to each subscribe (a working one
 * also sends `SessionSubscribed`), and every connection the page built. A connection keeps its handlers by event name and runs its
 * reconnecting, reconnected and close callbacks when the test drops, restores or closes it.
 */
export const hubServer = ({ listed = [], subscribe = () => Promise.resolve() } = {}) => {
  const server = { listed, subscribed: [], connections: [] };
  server.build = () => {
    const reconnecting = [];
    const reconnected = [];
    const closed = [];
    const connection = {
      ...eventHub(),
      state: 'Disconnected',
      start: async () => {
        connection.state = 'Connected';
      },
      stop: async () => {
        connection.state = 'Disconnected';
      },
      invoke: (method, ...values) => {
        if (method === 'GetMySessions') return Promise.resolve(server.listed);
        if (method === 'OpenSessionAsync')
          return Promise.resolve({ session: server.created, stageKey: null, context: null });
        // A subscribe that works sends the caller `SessionSubscribed` with the session before it
        // answers (`PrefillDaemonHubBase.SubscribeToSessionAsync`).
        if (method === 'SubscribeToSessionAsync') {
          server.subscribed.push(values[0]);
          return subscribe(server.subscribed.length).then(() =>
            connection.deliver(
              'SessionSubscribed',
              [server.created, ...server.listed].find((session) => session?.id === values[0])
            )
          );
        }
        return Promise.resolve(undefined);
      },
      onreconnecting: (handler) => reconnecting.push(handler),
      onreconnected: (handler) => reconnected.push(handler),
      onclose: (handler) => closed.push(handler),
      /** The socket drops and the client's automatic reconnect starts. */
      drop: () => {
        connection.state = 'Reconnecting';
        reconnecting.forEach((handler) => handler());
      },
      /** The automatic reconnect succeeds. */
      restore: async () => {
        connection.state = 'Connected';
        await Promise.all(reconnected.map((handler) => handler()));
      },
      /** The server ends the connection; the client may not reconnect it itself. */
      closeFromServer: () => {
        connection.state = 'Disconnected';
        closed.forEach((handler) => handler());
      }
    };
    server.connections.push(connection);
    return connection;
  };
  return server;
};

/** The Prefill page hook mounted on `server`, with the Activity Log beside it. */
export const mountPage = async (server) => {
  const browser = { addEventListener: () => undefined, removeEventListener: () => undefined };
  globalThis.window = browser;
  globalThis.document = { ...browser, hidden: false };
  globalThis.prefillHubServer = server;
  const storage = new Map();
  globalThis.prefillPageStorage = storage;
  const activityLog = [];
  const options = {
    onSessionEnd: () => undefined,
    addLog: (type, message) => {
      activityLog.push({ type, message });
      storage.set(ACTIVITY_LOG_KEY, JSON.stringify(activityLog));
    },
    onAuthStateChanged: () => undefined,
    clearAllPrefillStorage: () => {
      storage.delete(ACTIVITY_LOG_KEY);
      storage.delete('prefill_session_id');
      activityLog.length = 0;
    },
    hubPath: '/prefill-daemon',
    serviceId: 'steam'
  };
  const component = createComponent();
  const page = { activityLog, unmount: component.unmount };
  page.shown = component.render(() => usePrefillSignalR(options));
  page.settle = async () => {
    for (let pass = 0; pass < 10; pass += 1) {
      await turn();
      page.shown = component.render(() => usePrefillSignalR(options));
    }
  };
  await page.settle();
  return page;
};

export const leavePage = (page) => {
  page.unmount();
  delete globalThis.window;
  delete globalThis.document;
  delete globalThis.prefillHubServer;
  delete globalThis.prefillPageStorage;
};
