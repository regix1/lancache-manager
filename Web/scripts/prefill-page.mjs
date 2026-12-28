import { createComponent, eventHub, reactUrl, turn } from './component-hooks.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { answers, openTab } from './tab-page.mjs';
import {
  compileToUrl,
  compileTree,
  fakeHub,
  hubConnectionUrl,
  moduleUrl,
  server,
  settle,
  translator
} from './transpile-module.mjs';
import { prefillServiceConfig, prefillServiceConfigUrl } from './user-sessions-hook.mjs';

const t = translator('en');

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
      autoMaxConcurrency: 8,
      languages: ['en']
    },
    [`/api/steam-daemon/sessions/${SESSION_ID}/games`]: []
  };
};

/** The page's API answers, with the Riot prefill switched on too. */
export const riotAnswers = () => {
  const base = prefillAnswers();
  return {
    ...base,
    '/api/auth/status': { ...base['/api/auth/status'], riotPrefillEnabled: true }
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

export const prefillRun = (
  snapshotOverrides = {},
  progressOverrides = undefined,
  overrides = {}
) => {
  const base = runningRun();
  return {
    ...base,
    ...overrides,
    snapshot: { ...base.snapshot, ...snapshotOverrides },
    ...(progressOverrides !== undefined ? { progress: progressOverrides } : {})
  };
};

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
    version: 7,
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
) => prefillHubRoute('steam-daemon', serve, results);

/** `serve`, and the prefill hub `hub` faked from the page's first request. */
export const prefillHubRoute = (hub, serve, results) => {
  const routed = new WeakSet();
  return async (route) => {
    const page = route.request().frame().page();
    if (!routed.has(page)) {
      routed.add(page);
      await fakeHub(page, hub, results);
    }
    return serve(route);
  };
};

/** The one game in the library of the page `openPrefill` opens. */
export const LIBRARY_GAME = { appId: '10', name: 'Harbor Quest' };

/**
 * The Prefill page of a signed-in `service`, with the read of its settings `saved` held until
 * `release`: `runs` lists the runs it asked for, and `asked.sizes` counts the sizes.
 */
export const openPrefill = async (browser, service, saved) => {
  const settings = '/api/system/prefill-defaults';
  const path = `/api/${service.serviceBasePath}/sessions/${SESSION_ID}`;
  const base = prefillAnswers();
  const serve = server({
    ...base,
    '/api/auth/status': { ...base['/api/auth/status'], [service.sessionEnabledField]: true },
    '/api/prefill-admin/cache': [],
    [settings]: saved,
    [`${path}/games`]: [LIBRARY_GAME],
    [`${path}/runs`]: []
  });
  const posts = {
    [`${path}/cache-status`]: { upToDateAppIds: [], outdatedAppIds: [], unknownAppIds: [] },
    [`${path}/selected-apps`]: { message: 'Apps selected', count: 1 },
    [`${path}/prefill`]: { success: true, runId: RUN_ID }
  };
  const runs = [];
  const asked = { sizes: 0 };
  const answer = (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    if (request.method() !== 'POST' || !posts[pathname]) return serve(route);
    if (pathname === `${path}/prefill`) runs.push(request.postDataJSON());
    return route.fulfill({ json: posts[pathname] });
  };
  const held = heldRoute(answer, { hold: under(settings) });
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'lancache-selected-service': service.id },
    tab: 'prefill',
    shown: '.prefill-log-card',
    route: prefillHubRoute(service.hubPath.slice(1), held.route, {
      GetMySessions: [session()],
      get GetSelectedAppsStatusAsync() {
        asked.sizes += 1;
        return {
          totalDownloadSize: 5000,
          apps: [{ ...LIBRARY_GAME, downloadSize: 5000, isUpToDate: false }]
        };
      }
    })
  });
  return { ...opened, runs, asked, release: () => held.release(answer) };
};

/** The button of the Prefill page that starts `command`. */
export const buttonOf = (page, command) =>
  page.getByRole('button', { name: t(`prefill.commands.${command}.label`) }).first();

/** Picks the one game of the library, as the button that prefills the picked games needs one. */
export const pickGame = async (page) => {
  await buttonOf(page, 'select-apps').click();
  const dialog = page.locator('[role="dialog"]');
  await dialog.getByText(LIBRARY_GAME.name, { exact: true }).first().click();
  await dialog.getByRole('button', { name: t('prefill.gameSelection.saveSelection') }).click();
  await dialog.waitFor({ state: 'detached' });
};

let promptCounter = 0;
export const makeChallenge = (credentialType, extra = {}) => ({
  type: 'credential-challenge',
  challengeId: `prompt-${(promptCounter += 1)}`,
  credentialType,
  serverPublicKey: '',
  createdAt: new Date().toISOString(),
  expiresAt: new Date(Date.now() + 300_000).toISOString(),
  loginAttempt: 1,
  ...extra
});

/**
 * `serve`, with the four sign-in routes of the Prefill page's `service` session answered here: a
 * start gives the prompt `first`, a credential and a cancel say yes, and a read of the prompt finds
 * none. `sent.cancels` counts the cancels.
 */
export const signInRoute = (service, first, serve, sent) => {
  const root = `/api/${service}-daemon/sessions/${SESSION_ID}/`;
  return async (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    const name = pathname.startsWith(root) ? pathname.slice(root.length) : '';
    const method = request.method();
    if (method === 'POST' && name === 'login') return route.fulfill({ json: first });
    if (method === 'POST' && name === 'credential') {
      return route.fulfill({ json: { message: 'Credential sent' } });
    }
    if (method === 'POST' && name === 'cancel-login') {
      sent.cancels += 1;
      return route.fulfill({ json: { message: 'Login canceled' } });
    }
    if (method === 'GET' && name === 'challenge') return route.fulfill({ status: 204, body: '' });
    return serve(route);
  };
};

/** The button of the Prefill page that opens the sign-in dialog of `service`. */
export const loginButton = (page, service) =>
  page.getByRole('button', {
    name: t('prefill.auth.loginToService', {
      service: t(`prefill.persistent.services.${service}`)
    }),
    exact: true
  });

/** The title of the step that waits for the approval on the phone. */
export const phoneStep = (page) => page.getByText(t('modals.steamAuth.mobileConfirmation.title'));

/** Types a name and a password into the open Steam sign-in dialog and sends them. */
export const fillAndSubmitSteam = async (page) => {
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.locator('input:not([type="password"])').first().fill('alice');
  await dialog.locator('input[type="password"]').first().fill('secret');
  await dialog
    .getByRole('button', { name: t('modals.steamAuth.actions.login'), exact: true })
    .press('Enter');
};

/** Seconds left on the clock of the sign-in dialog `dialog`, or null without one. */
export const secondsLeft = async (dialog) => {
  const match = /Expires in (?:(\d+)m )?(\d+)s/.exec(await dialog.innerText());
  return match === null ? null : Number(match[1] ?? 0) * 60 + Number(match[2]);
};

export const submitSteamPhoneStep = async (page) => {
  await fillAndSubmitSteam(page);
  await phoneStep(page).waitFor({ timeout: 6000 });
  await page.evaluate(settle);
};

/** Stands in for the handlers of the sign-in pushes, which do nothing. */
export const signInPushes = moduleUrl(`
  export const handleLoginAuthState = () => undefined;
  export const handleLoginChallenge = () => undefined;
  export const handleLoginSession = () => undefined;
`);

/** Stands in for the sign-in store: a session that is signed in, with no attempt going. */
export const signInStore = moduleUrl(`
  export const getPersistentLoginState = () => ({ authenticated: true });
  export const hasActivePersistentLogin = () => false;
  export const persistentLoginMessages = () => ({});
  export const reconcilePersistentLoginFromServer = async () => 'none';
  export const restorePersistentLoginClock = () => undefined;
  export const resetPersistentLoginState = () => undefined;
`);

const { GAME_SERVICES } = await import(await compileToUrl('../src/types/gameService.ts'));

/** Whether a prefill session of each service needs a sign-in, by service id, from the shipped table. */
export const NEEDS_SIGN_IN = Object.fromEntries(
  GAME_SERVICES.map(({ id }) => [id, prefillServiceConfig(id).requiresLogin])
);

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
  '@services/hubConnection': hubConnectionUrl,
  // The run list goes through `fetch`; a test that ends or cancels a run gives the server it mounts on
  // `endRun` or `cancelRun`.
  '@services/api.service': moduleUrl(`
    export default {
      getFetchOptions: () => ({}),
      handleResponse: async (answer) => answer,
      cancelPrefillRun: (...values) => globalThis.prefillHubServer.cancelRun(...values),
      endReconnectingPrefillRun: (...values) => globalThis.prefillHubServer.endRun(...values)
    };
  `),
  '@utils/error': await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  }),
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
  './prefillServiceConfig': prefillServiceConfigUrl,
  '@components/features/management/schedules/scheduled-prefill/usePersistentLoginChallengeSignalR':
    signInPushes,
  '@components/features/management/schedules/scheduled-prefill/persistentLoginStore': signInStore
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

/**
 * A hub server backed by `hubServer()` whose connections forward every `invoke` call to
 * `handler(server, connection, index, method, args)`.
 */
export const createCustomHubServer = (handler) => {
  const server = { listed: [], created: undefined, subscribed: [], connections: [] };
  const base = hubServer();
  server.build = () => {
    const connection = base.build();
    const index = base.connections.length - 1;
    connection.invoke = (method, ...args) => handler(server, connection, index, method, args);
    server.connections.push(connection);
    return connection;
  };
  return server;
};

/** The Prefill page hook of one service mounted on `server`, with the Activity Log beside it. */
export const mountPage = async (server, serviceId = 'steam') => {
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
    // As `handleAuthStateChanged` in `PrefillPanel.tsx`: a sign-in state marks the page.
    onAuthStateChanged: (state) => {
      if (state !== 'LoggingIn') page.shown.setIsLoggedIn(state === 'Authenticated');
    },
    clearAllPrefillStorage: () => {
      storage.delete(ACTIVITY_LOG_KEY);
      storage.delete('prefill_session_id');
      activityLog.length = 0;
    },
    hubPath: '/prefill-daemon',
    serviceId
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
