import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createComponent, reactUrl } from './component-hooks.mjs';
import {
  bindLifted,
  compileToUrl,
  liftConstArrow,
  moduleUrl,
  transpile,
  MemoryStorage
} from './transpile-module.mjs';

// Drivers for the prefill sign-in hooks, shared by the tests that run them: components drawn on
// `hookStore`, the guest (`usePrefillSteamAuth`) driver on a faked hub, and the
// persistent-container (`usePersistentPrefillAuth`) driver on a faked API and push socket.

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
  '@contexts/notifications': moduleUrl(
    'const n={addNotification:()=>"card",removeNotification(){}};export const useNotifications=()=>n;'
  ),
  './useErrorHandler': moduleUrl(
    'const n={notifyError(...args){globalThis.loginTest.notified?.push(args);},notifySuccess(){}};export const useErrorHandler=()=>n;export const useNotifySuccess=()=>n;'
  ),
  '@utils/error': moduleUrl('export const getErrorMessage=error=>error.message;'),
  './loginAttemptTimeout': timeoutUrl,
  './authStage': authStageUrl,
  '@components/features/prefill/hooks/prefillConstants': moduleUrl(
    'export const getEventName=name=>name;'
  )
};
const compileGuest = async (source) => {
  let output = transpile(source);
  for (const [name, url] of Object.entries(aliases))
    output = output.split(`from '${name}'`).join(`from '${url}'`);
  return (await import(moduleUrl(output))).usePrefillSteamAuth;
};
const guestPath = process.env.PREFILL_STEAM_AUTH_SOURCE ?? '../src/hooks/usePrefillSteamAuth.ts';
const useGuest = await compileGuest(readFileSync(new URL(guestPath, import.meta.url), 'utf8'));

const messages = {
  noResult: 'prefill.persistent.errors.noResult',
  timedOut: 'prefill.persistent.loginTimedOut'
};
const storePath =
  process.env.PERSISTENT_LOGIN_STORE_SOURCE ??
  '../src/components/features/management/schedules/scheduled-prefill/persistentLoginStore.ts';
const hookPath =
  process.env.PERSISTENT_LOGIN_HOOK_SOURCE ?? '../src/hooks/usePersistentPrefillAuth.ts';
let sequence = 0;
async function persistent(storage, service = 'Steam', rearm = false) {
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
  globalThis.loginTest = {
    translate: (key) => key,
    api: {
      getActivePrefillSessions: async (...args) => {
        calls.push(['sessions', ...args]);
        return sessions();
      },
      startPersistentLogin: async (...args) => {
        calls.push(['start', ...args]);
        return start();
      },
      getPersistentChallenge: async (...args) => {
        calls.push(['poll', ...args]);
        return poll();
      },
      providePersistentCredential: async (...args) => {
        calls.push(['submit', ...args]);
        return provide(...args);
      },
      cancelPersistentLogin: async (...args) => {
        calls.push(['cancel', ...args]);
        return cancel();
      }
    }
  };
  const apiUrl = moduleUrl(
    'export default new Proxy({}, {get:(_target,key)=>(...args)=>globalThis.loginTest.api[key](...args)});'
  );
  const storageUrl = `${await compileToUrl('../src/utils/storage.ts')}#${id}`;
  const storeAliases = {
    react: reactUrl,
    '@services/api.service': apiUrl,
    '@utils/storage': storageUrl,
    '@hooks/authStage': authStageUrl,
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
          'clockMessages.set(service, messages);',
          'clockMessages.set(service, messages); sessionStore.setJSON(`persistent-login-deadline:${service}`, admitted);'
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
  const hooksUrl = await compileToUrl(hookPath, {
    react: reactUrl,
    'react-i18next': aliases['react-i18next'],
    '@services/api.service': apiUrl,
    '@services/apiError': apiErrorUrl,
    '@utils/error': aliases['@utils/error'],
    '@utils/uuid': await compileToUrl('../src/utils/uuid.ts'),
    './loginAttemptTimeout': timeoutUrl,
    './authStage': authStageUrl,
    '@components/features/management/schedules/scheduled-prefill/persistentLoginStore': storeUrl
  });
  const hooks = await import(hooksUrl);
  const instance = createComponent();
  const render = () => instance.render(() => hooks.usePersistentPrefillAuth({ service }));
  const host = await import(
    await compileToUrl(
      '../src/components/features/management/schedules/scheduled-prefill/login/usePersistentLoginHost.ts',
      {
        react: reactUrl,
        'react-i18next': aliases['react-i18next'],
        '@hooks/useHeldValue': await compileToUrl('../src/hooks/useHeldValue.ts', {
          react: reactUrl
        }),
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
      '@utils/error': aliases['@utils/error'],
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
  return {
    store,
    storage: (await import(storageUrl)).sessionStore,
    hide: () => page.dispatchEvent(new Event('pagehide')),
    show: () => page.dispatchEvent(new Event('pageshow')),
    depart() {
      subscriptions.forEach(([name, handler]) => page.removeEventListener(name, handler));
      instance.unmount();
      listener.unmount();
      hostInstance.unmount();
    },
    render,
    calls,
    handlers,
    // The one read the push hook makes when the socket comes back.
    reconnect: () => globalThis.loginTest.reconnect(),
    // The platform hook at `path` (Xbox, Epic), run on this driver's core hook and store.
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
      instance.unmount();
      listener.unmount();
      hostInstance.unmount();
      subscriptions.forEach(([name, handler]) => page.removeEventListener(name, handler));
    }
  };
}

/** A persistent Steam sign-in at its code step, showing a failure. */
const persistentCodeStep = async () => {
  const flow = await persistent(new MemoryStorage());
  flow.reply = { ...challenge('code-1', '2fa'), sessionId: 'session' };
  await flow.start();
  flow.store.updatePersistentLoginState('Steam', (state) => ({ ...state, error: 'shown failure' }));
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
      ApiService: {},
      t: (key) => key,
      login: { current: null },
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

function guest(useHook = useGuest, serviceId = 'steam', sessionLoginAttempt = 6) {
  globalThis.loginTest = { translate: (key) => key };
  const instance = createComponent();
  const calls = [];
  const outcomes = { success: 0, errors: [] };
  let reply = challenge('first', serviceId === 'xbox' ? 'device-code' : 'device-confirmation');
  let cancel = async () => undefined;
  let provide = async () => undefined;
  let waits = [];
  let refusal = null;
  const makeSocket = () => {
    const handlers = new Map();
    return {
      handlers,
      on(name, fn) {
        handlers.set(name, fn);
      },
      off(name) {
        handlers.delete(name);
      },
      async invoke(name, ...args) {
        calls.push([name, ...args]);
        if (name === 'BeginLoginAsync')
          return refusal ?? { challenge: await reply, stageKey: null, context: null };
        if (name === 'CancelLoginAsync' || name === 'CancelLoginAttemptAsync') return cancel();
        if (name === 'ProvideCredentialAsync') return provide(...args);
        if (name === 'WaitForChallengeAsync') return waits.shift() ?? null;
        return null;
      }
    };
  };
  let socket = makeSocket();
  const render = () =>
    instance.render(() =>
      useHook({
        sessionId: 'session',
        sessionLoginAttempt,
        hubConnection: socket,
        serviceId,
        onSuccess: () => outcomes.success++,
        onError: (message) => outcomes.errors.push(message)
      })
    );
  return {
    calls,
    outcomes,
    render,
    get socket() {
      return socket;
    },
    set reply(value) {
      reply = value;
    },
    set refusal(value) {
      refusal = value;
    },
    set cancel(value) {
      cancel = value;
    },
    set provide(value) {
      provide = value;
    },
    wait(...values) {
      waits.push(...values);
    },
    reconnect() {
      socket = makeSocket();
      render();
    },
    async start() {
      let result = render();
      result.actions.setUsername('user');
      result.actions.setPassword('password');
      result = render();
      await result.actions.handleAuthenticate();
      render();
      return render();
    },
    unmount() {
      instance.unmount();
    }
  };
}

export {
  ApiError,
  challenge,
  codeDuringPhoneWait,
  compileGuest,
  deferred,
  getAuthStage,
  guest,
  guestPath,
  logoutOf,
  messages,
  permissions,
  persistent,
  persistentCodeStep,
  useGuest
};
