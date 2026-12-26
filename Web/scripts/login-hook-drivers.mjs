import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createComponent, reactUrl, turns } from './component-hooks.mjs';
import { isUnansweredError } from './failure-attempt.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  liftConstArrow,
  moduleUrl,
  transpile,
  MemoryStorage
} from './transpile-module.mjs';

// Drivers for the prefill sign-in hooks, shared by the tests that run them: components drawn on
// `hookStore`, and the driver of the shared sign-in (`usePersistentPrefillAuth`) on a faked API and push socket,
// for an always-on container and for the sessions of the Prefill page.

const timeoutUrl = await compileToUrl('../src/hooks/loginAttemptTimeout.ts');
const authStageUrl = await compileToUrl('../src/hooks/authStage.ts');
const { getAuthStage } = await import(authStageUrl);
const apiErrorUrl = moduleUrl(
  'export class ApiError extends Error { constructor(status, body) { super(body?.error); this.status = status; this.body = body; } }'
);
const { ApiError } = await import(apiErrorUrl);
const aliases = {
  react: reactUrl,
  'react-i18next': moduleUrl(
    'export const useTranslation=()=>({t:globalThis.loginTest.translate});'
  ),
  './useErrorHandler': moduleUrl(
    'const n={notifyError(...args){globalThis.loginTest.notified?.push(args);},notifySuccess(){}};export const useErrorHandler=()=>n;export const useNotifySuccess=()=>n;'
  )
};
const messages = {
  noResult: 'prefill.persistent.errors.noResult',
  timedOut: 'prefill.persistent.loginTimedOut',
  codeRejected: 'modals.steamAuth.errors.codeRejected',
  confirmationSendFailed: 'prefill.auth.errors.confirmationSendFailed',
  approvalTimedOut: 'prefill.auth.approvalTimedOut'
};
const storePath =
  process.env.PERSISTENT_LOGIN_STORE_SOURCE ??
  '../src/components/features/management/schedules/scheduled-prefill/persistentLoginStore.ts';
const hookPath =
  process.env.PERSISTENT_LOGIN_HOOK_SOURCE ?? '../src/hooks/usePersistentPrefillAuth.ts';
let sequence = 0;
async function persistent(storage, service = 'Steam', rearm = false, errorUrl = undefined) {
  const id = ++sequence;
  const page = new EventTarget();
  const subscriptions = [];
  globalThis.window = {
    addEventListener(name, handler) {
      subscriptions.push([name, handler]);
      page.addEventListener(name, handler);
    }
  };
  globalThis.sessionStorage = storage;
  globalThis.localStorage = new MemoryStorage();
  const calls = [];
  let reply = { ...challenge('first', 'password'), sessionId: 'session' };
  let cancel = async () => true;
  let poll = async () => reply;
  let start = async () => reply;
  let provide = async () => undefined;
  let sessions = async () => [];
  globalThis.loginApis ??= new Map();
  globalThis.loginTest = { translate: (key) => key };
  // Each driver keeps its own API, so two tabs in one test never answer for each other.
  globalThis.loginApis.set(id, {
    getActivePrefillSessions: async (...args) => {
      calls.push(['sessions', ...args]);
      return sessions();
    },
    startPersistentLogin: async (...args) => {
      calls.push(['start', ...args]);
      return start(...args);
    },
    getPersistentChallenge: async (...args) => {
      calls.push(['poll', ...args]);
      return poll(...args);
    },
    providePersistentCredential: async (...args) => {
      calls.push(['submit', ...args]);
      return provide(...args);
    },
    cancelPersistentLogin: async (...args) => {
      calls.push(['cancel', ...args]);
      return cancel(...args);
    }
  });
  const apiUrl = moduleUrl(
    `export default new Proxy({}, {get:(_target,key)=>(...args)=>globalThis.loginApis.get(${id})[key](...args)});`
  );
  const storageUrl = `${await compileToUrl('../src/utils/storage.ts')}#${id}`;
  const constantsUrl = await compileToUrl(
    '../src/components/features/prefill/persistentPrefillConstants.ts'
  );
  const storeAliases = {
    react: reactUrl,
    '@services/api.service': apiUrl,
    '@components/features/prefill/persistentPrefillConstants': constantsUrl,
    '@hooks/loginAttemptTimeout': timeoutUrl,
    '@utils/storage': storageUrl,
    '@hooks/authStage': authStageUrl,
    '@hooks/useEndedAttemptAccess': await compileToUrl('../src/hooks/useEndedAttemptAccess.ts', {
      react: reactUrl
    }),
    './typeGuards': await compileToUrl(
      '../src/components/features/management/schedules/scheduled-prefill/typeGuards.ts'
    )
  };
  let storeUrl = `${await compileToUrl(storePath, storeAliases)}#${id}`;
  if (rearm) {
    const source = readFileSync(new URL(storePath, import.meta.url), 'utf8');
    let copy = source
      .replace(
        'armPersistentLoginTimeout(service, current.loginDeadline, messages);',
        'armPersistentLoginTimeout(service, Date.now() + 600000, messages);'
      )
      .replace(
        'armPersistentLoginTimeout(service, deadline, messages);',
        'if (active !== undefined) armPersistentLoginTimeout(service, deadline, messages);'
      )
      .replace('if (clock) deadline = Math.min(deadline, clock.deadline);', '');
    if (rearm === 'continuous') {
      copy = source
        .replaceAll('sessionStore.removeItem(`persistent-login-deadline:${service}`)', 'true')
        .replace(
          'clocks.set(service, admitted);\n  clockMessages.set(service, messages);',
          'clocks.set(service, admitted);\n  clockMessages.set(service, messages); sessionStore.setJSON(`persistent-login-deadline:${service}`, admitted);'
        )
        .replace(
          "window.addEventListener('pagehide', () => {",
          "window.addEventListener('pagehide', () => { return;"
        );
    }
    assert.notEqual(copy, source);
    let output = transpile(copy);
    for (const [name, url] of Object.entries(storeAliases))
      output = output.split(`from '${name}'`).join(`from '${url}'`);
    storeUrl = `${moduleUrl(output)}#${id}`;
  }
  const store = await import(storeUrl);
  errorUrl ??= await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  });
  const hooksUrl = await compileToUrl(hookPath, {
    react: reactUrl,
    'react-i18next': aliases['react-i18next'],
    '@services/api.service': apiUrl,
    '@services/apiError': apiErrorUrl,
    '@components/features/prefill/persistentPrefillConstants': constantsUrl,
    '@utils/error': errorUrl,
    '@utils/uuid': await compileToUrl('../src/utils/uuid.ts'),
    './loginAttemptTimeout': timeoutUrl,
    './authStage': authStageUrl,
    '@components/features/management/schedules/scheduled-prefill/persistentLoginStore': storeUrl
  });
  const hooks = await import(hooksUrl);
  const instance = createComponent();
  const render = () => instance.render(() => hooks.usePersistentPrefillAuth({ loginKey: service }));
  const host = await import(
    await compileToUrl(
      '../src/components/features/management/schedules/scheduled-prefill/login/usePersistentLoginHost.ts',
      {
        react: reactUrl,
        'react-i18next': aliases['react-i18next'],
        '../persistentLoginStore': storeUrl
      }
    )
  );
  const hostInstance = createComponent();
  const handlers = new Map();
  const signalUrl = await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/usePersistentLoginChallengeSignalR.ts',
    {
      react: reactUrl,
      'react-i18next': aliases['react-i18next'],
      '@contexts/SignalRContext/useSignalR': moduleUrl(
        `export const useSignalR=()=>globalThis.loginTest.signal;`
      ),
      '@services/api.service': apiUrl,
      '@components/features/prefill/persistentPrefillConstants': constantsUrl,
      '@utils/error': errorUrl,
      './persistentLoginStore': storeUrl,
      './constants': moduleUrl(
        "export const SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS=['steam','epic','xbox'];"
      ),
      './scheduledPrefillPlatformUi': moduleUrl(
        'export const getPersistentServiceId=value=>value[0].toUpperCase()+value.slice(1);'
      ),
      './persistentPrefillSignalREvents': moduleUrl(
        "export const getPersistentPrefillCredentialChallengeEvent=service=>'challenge:'+service;export const getPersistentPrefillAuthStateChangedEvent=service=>'auth:'+service;export const getPersistentPrefillSessionUpdatedEvent=service=>'session:'+service;"
      ),
      '@hooks/useReconnectRefetch': moduleUrl(
        'export const useReconnectRefetch=(_connected,read)=>{globalThis.loginTest.reconnect=read;};'
      )
    }
  );
  const signal = await import(signalUrl);
  globalThis.loginTest.signal = {
    isConnected: true,
    on(name, handler) {
      handlers.set(name, handler);
    },
    off(name) {
      handlers.delete(name);
    }
  };
  const listener = createComponent();
  listener.render(() =>
    signal.usePersistentLoginChallengeSignalR({
      enabled: true,
      containersByService: new Map([[service, { sessionId: 'session' }]])
    })
  );
  const pages = [];
  const pageKeys = [];
  // A Prefill page session's sign-in on this driver's store: the platform's own hook under the session's key,
  // and what the page hands over from its hub.
  const sessionDriver = async (platform = service, sessionId = 'page') => {
    const key = sessionId === null ? null : `${platform}:${sessionId}`;
    if (key !== null) pageKeys.push(key);
    const hookExport = `usePersistent${platform}Auth`;
    const { [hookExport]: usePageAuth } = await import(
      await compileToUrl(`../src/hooks/${hookExport}.ts`, {
        react: reactUrl,
        './usePersistentPrefillAuth': hooksUrl,
        '@components/features/management/schedules/scheduled-prefill/persistentLoginStore': storeUrl
      })
    );
    const page = createComponent();
    pages.push(page);
    const draw = () => page.render(() => usePageAuth({ loginKey: key }));
    const translate = (text) => text;
    return {
      key,
      sessionId,
      render: () => {
        draw();
        return draw();
      },
      get entry() {
        return store.getPersistentLoginState(key);
      },
      /** This page's own requests, by name. */
      sent: (request) => calls.filter(([call, sentKey]) => call === request && sentKey === key),
      /** Types the account and submits the first form, as the page does it. Epic and Xbox have no field in it. */
      logIn() {
        if (platform === 'Steam') {
          this.render().actions.setUsername('alice');
          this.render().actions.setPassword('secret');
        }
        return this.render().actions.handleAuthenticate();
      },
      prompt: (challenge) => signal.handleLoginChallenge(key, { sessionId, challenge }, translate),
      state: (authState, loginAttempt) =>
        signal.handleLoginAuthState(key, { sessionId, authState, loginAttempt }),
      session: (fields) => signal.handleLoginSession(key, { id: sessionId, ...fields }, translate),
      read: () =>
        store.reconcilePersistentLoginFromServer(
          key,
          sessionId,
          store.persistentLoginMessages(translate, key),
          (ending) => ending.stageKey
        )
    };
  };
  return {
    store,
    sessionDriver,
    storage: (await import(storageUrl)).sessionStore,
    hide: () => page.dispatchEvent(new Event('pagehide')),
    show: () => page.dispatchEvent(new Event('pageshow')),
    depart() {
      subscriptions.forEach(([name, handler]) => page.removeEventListener(name, handler));
      instance.unmount();
      listener.unmount();
      hostInstance.unmount();
      pages.forEach((page) => page.unmount());
    },
    render,
    calls,
    handlers,
    // The one read the push hook makes when the socket comes back.
    reconnect: () => globalThis.loginTest.reconnect(),
    // The platform hook at `path` (Steam, Epic, Xbox), run on this driver's core hook and store.
    async platformHook(path) {
      return import(
        await compileToUrl(path, {
          react: reactUrl,
          './usePersistentPrefillAuth': hooksUrl,
          './useErrorHandler': aliases['./useErrorHandler'],
          '@components/features/management/schedules/scheduled-prefill/persistentLoginStore':
            storeUrl
        })
      );
    },
    // The Steam window's own hook (`SteamPersistentLogin` draws its state), on this driver's store.
    async steamHook() {
      return import(
        await compileToUrl('../src/hooks/usePersistentSteamAuth.ts', {
          './usePersistentPrefillAuth': hooksUrl
        })
      );
    },
    view() {
      const state = render().state;
      // PersistentLoginHost passes open while its container runs and is not signed in.
      return hostInstance.render(() =>
        host.usePersistentLoginHost({
          service,
          state,
          startLogin: async () => {
            calls.push(['host-start']);
          },
          resumeModal: () => {
            calls.push(['resume']);
          },
          open: true,
          isRunning: true,
          isAuthenticated: false,
          onAuthenticated: () => undefined,
          autoStart: true
        })
      );
    },
    reveal() {
      return this.view().opened;
    },
    get reply() {
      return reply;
    },
    set reply(value) {
      reply = value;
    },
    set poll(value) {
      poll = value;
    },
    set sessions(value) {
      sessions = value;
    },
    set provide(value) {
      provide = value;
    },
    set cancel(value) {
      cancel = value;
    },
    set startReply(value) {
      start = value;
    },
    async start() {
      store.setPersistentLoginStartSessionId(service, 'session');
      await render().actions.start();
      return store.getPersistentLoginState(service);
    },
    async restore() {
      return store.reconcilePersistentLoginFromServer(service, 'session', messages);
    },
    close() {
      store.resetPersistentLoginState(service);
      pageKeys.forEach((key) => store.resetPersistentLoginState(key));
      instance.unmount();
      pages.forEach((page) => page.unmount());
      listener.unmount();
      hostInstance.unmount();
      subscriptions.forEach(([name, handler]) => page.removeEventListener(name, handler));
    }
  };
}

/** One browser tab, closed when the test ends. */
const openTabOn = async (t, storage = new MemoryStorage(), service = 'Steam') => {
  t.mock.method(console, 'error', () => undefined);
  const flow = await persistent(storage, service);
  t.after(() => flow.close());
  return flow;
};

/** Each step that asks for a typed code: its service, the setter of its box, and the state that shows it. */
const CODE_STEPS = {
  '2fa': ['Steam', 'setTwoFactorCode', 'needsTwoFactor'],
  steamguard: ['Steam', 'setEmailCode', 'needsEmailCode'],
  'authorization-url': ['Epic', 'setAuthorizationCode', 'needsAuthorizationCode']
};

/** Types a code into the box of `type` and submits it. `signIn` is a page of `sessionDriver` or the tab itself. */
const sendCode = (signIn, type) => {
  signIn.render().actions[CODE_STEPS[type][1]]('12345');
  return signIn.render().actions.handleAuthenticate();
};

/** The Prefill page of `flow` at the code step of `service`, whose daemon asks for `type` with `fields`. */
const pageAtCodeStep = async (flow, service, type, fields) => {
  const page = await flow.sessionDriver(service);
  flow.startReply = async () => ask('code-1', type, fields);
  void page.logIn();
  await turns(3);
  return page;
};

/** The sign-in window of the container of `flow`, at the same step. */
const containerAtCodeStep = async (flow, service, type, fields) => {
  flow.reply = { ...challenge('code-1', type), ...fields, sessionId: 'session' };
  await flow.start();
  const hook = `usePersistent${service}Auth`;
  const { [hook]: useContainerAuth } = await flow.platformHook(`../src/hooks/${hook}.ts`);
  const component = createComponent();
  return {
    render: () => component.render(() => useContainerAuth()),
    unmount: component.unmount
  };
};

/** A persistent Steam sign-in at its code step, showing a failure. */
const persistentCodeStep = async () => {
  const flow = await persistent(new MemoryStorage());
  flow.reply = { ...challenge('code-1', '2fa'), sessionId: 'session' };
  await flow.start();
  flow.store.updatePersistentLoginState('Steam', (state) => ({
    ...state,
    error: { text: 'shown failure' }
  }));
  return flow;
};

/** The scheduled card's Logout, run on the driver's store while its sign-in is open. */
const logoutOf = (flow) =>
  bindLifted(
    liftConstArrow(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'handleLogoutPersistent'
    ),
    {
      containersByServiceKey: new Map([['steam', { service: 'Steam', sessionId: 'session' }]]),
      act: (_serviceKey, _action, run) => run(() => true),
      getPersistentServiceId: () => 'Steam',
      hasActivePersistentLogin: flow.store.hasActivePersistentLogin,
      endPersistentLogin: flow.store.endPersistentLogin,
      signedInLogoutsRef: { current: new Set() },
      isUnansweredError,
      ApiService: {},
      t: (key) => key,
      login: { current: new Map() },
      resetPersistentLoginState: flow.store.resetPersistentLoginState,
      setPersistentLoginTarget: () => undefined
    }
  );

function challenge(id, type = 'device-confirmation', expiry = Date.now() + 86400000) {
  return {
    type: 'challenge',
    challengeId: id,
    credentialType: type,
    serverPublicKey: 'key',
    createdAt: new Date().toISOString(),
    expiresAt: new Date(expiry).toISOString(),
    operationId: 'operation',
    loginAttempt: 7
  };
}

/** The prompt a session's server hands out; `attempt` also names its operation. */
const ask = (id, type, { sessionId = 'page', attempt = 8, ...fields } = {}) => ({
  ...challenge(id, type),
  operationId: `operation-${sessionId}-${attempt}`,
  loginAttempt: attempt,
  sessionId,
  ...fields
});

/** A daemon's code challenge sent while the phone approval still waits. */
function codeDuringPhoneWait(id = 'code') {
  return { ...challenge(id, '2fa'), duringPhoneApproval: true };
}

function deferred() {
  let resolve;
  let reject;
  const promise = new Promise((done, fail) => {
    resolve = done;
    reject = fail;
  });
  return { promise, resolve, reject };
}

/** A permissions answer whose cache folder is `writable`. */
const permissions = (writable) => ({
  ok: true,
  json: async () => ({
    logs: { readOnly: false, exists: true, writable: true, path: '/logs' },
    cache: { readOnly: false, exists: true, writable, path: '/cache' },
    dockerSocket: { available: true }
  })
});

export {
  ApiError,
  ask,
  challenge,
  CODE_STEPS,
  codeDuringPhoneWait,
  containerAtCodeStep,
  deferred,
  getAuthStage,
  logoutOf,
  messages,
  openTabOn,
  pageAtCodeStep,
  permissions,
  persistent,
  persistentCodeStep,
  sendCode
};
