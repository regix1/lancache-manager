import assert from 'node:assert/strict';
import ts from 'typescript';
import { createComponent, reactUrl, turn as settle } from './component-hooks.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  moduleUrl,
  parseSource,
  collectNodes
} from './transpile-module.mjs';

/**
 * The Epic, Xbox and Steam sign-in hooks on one stand-in server and one hook runtime. Moved unchanged from
 * `test-integration-ownership-ui.mjs`; `loseSteamAnswer` gained the hook it mounts as an optional parameter.
 */

const reasonUrl = await compileToUrl('../src/types.ts');
const { getIntegrationReasonKey, integrationReasonKeys, isIntegrationReason } = await import(
  reasonUrl
);
const i18nStub = moduleUrl('export default { t: (key) => key };');
const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
  '@/i18n': i18nStub,
  '@utils/constants': moduleUrl('export const APP_EVENTS = {};')
});
const { ApiError, buildApiError } = await import(apiErrorUrl);
const apiSource = parseSource('src/services/api.service.ts');
const apiMethods = collectNodes(
  apiSource,
  (node) =>
    ts.isMethodDeclaration(node) &&
    [
      'assertIntegrationAccess',
      'getEpicMappingAuthStatus',
      'getXboxMappingAuthStatus',
      'getPersistentIntegrationLoginAvailability',
      'handleResponse'
    ].includes(node.name.getText(apiSource))
);
assert.equal(apiMethods.length, 5);
const ApiService = bindLifted(
  `() => {
  class ApiService {
    static getFetchOptions() { return {}; }
    ${apiMethods.map((node) => node.getText(apiSource)).join('\n')}
  }
  return ApiService;
}`,
  {
    ApiError,
    buildApiError,
    isIntegrationReason,
    i18n: { t: (key) => key },
    API_BASE: '/api',
    SAVE_TIMEOUT_MS: 30000
  }
)();
const errorUrl = await compileTree('../src/utils/error.ts', { '@/i18n': i18nStub });
const aliases = {
  react: reactUrl,
  'react-i18next': moduleUrl('const t=key=>key; export const useTranslation=()=>({t});'),
  '@contexts/useAuth': moduleUrl('export const useAuth=()=>globalThis.integrationTest.auth;'),
  '@contexts/SignalRContext/useSignalR': moduleUrl(
    'const hub={on(){},off(){},isConnected:true};export const useSignalR=()=>hub;'
  ),
  '@contexts/notifications': moduleUrl(
    'const n={addNotification:(card)=>{(globalThis.integrationTest.notifications??=[]).push(card);return "card"},updateNotification:(id,patch)=>{(globalThis.integrationTest.notificationUpdates??=[]).push({id,patch})},removeNotification(){},scheduleAutoDismiss(){}};export const useNotifications=()=>n;export const NOTIFICATION_IDS={};'
  ),
  '@services/api.service': moduleUrl(
    'export default new Proxy({}, {get:(_target,key)=>(...args)=>globalThis.integrationTest.api[key](...args)});'
  ),
  '@services/apiError': apiErrorUrl,
  '@utils/uuid': moduleUrl(
    'export const createUuid=()=>`attempt-${++globalThis.integrationTest.sequence}`;'
  ),
  '@utils/error': moduleUrl(
    `import { isUnansweredError } from '${errorUrl}'; export { isUnansweredError }; export const getErrorMessage = (error) => error.message; export const getChangeErrorMessage = (error) => isUnansweredError(error) ? 'common.errors.changeNoAnswer' : error.message;`
  ),
  '@utils/saveQueue': moduleUrl('export const SAVE_TIMEOUT_MS=30000;'),
  '../types': reasonUrl,
  '@components/modals/auth/accessReason': await compileToUrl(
    '../src/components/modals/auth/accessReason.ts',
    { '../../../types': reasonUrl }
  ),
  './useErrorHandler': moduleUrl(
    'const handler={notifyError(){}};export const useErrorHandler=()=>handler;'
  ),
  './useReconnectRefetch': moduleUrl('export const useReconnectRefetch=()=>{};'),
  './useTimeoutCallback': await compileToUrl('../src/hooks/useTimeoutCallback.ts', {
    react: reactUrl
  }),
  './useEpicMappingRun': moduleUrl(
    'const clear=()=>{};export const useEpicMappingRun=()=>({run:{phase:"none",percent:0,stageKey:null,context:null},clear});'
  ),
  './loginAttemptTimeout': moduleUrl('export const STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS=60000;'),
  '@contexts/useSteamWebApiStatus': moduleUrl(
    'const refresh=async()=>{globalThis.integrationTest.keyRefreshes=(globalThis.integrationTest.keyRefreshes??0)+1;};export const useSteamWebApiStatus=()=>({status:globalThis.integrationTest.keyStatus,error:globalThis.integrationTest.keyError,refresh});'
  )
};
aliases['./useNewestRead'] = await compileToUrl('../src/hooks/useNewestRead.ts', {
  react: reactUrl
});
aliases['./useEndedAttemptAccess'] = await compileToUrl('../src/hooks/useEndedAttemptAccess.ts', {
  react: reactUrl
});
aliases['./useSignInEndingWait'] = await compileToUrl(
  '../src/hooks/useSignInEndingWait.ts',
  aliases
);
const { useEpicMappingAuth } = await import(
  await compileToUrl('../src/hooks/useEpicMappingAuth.ts', aliases)
);
const { useXboxMappingAuth } = await import(
  await compileToUrl('../src/hooks/useXboxMappingAuth.ts', aliases)
);
const { useSteamLoginFlow } = await import(
  await compileToUrl('../src/hooks/useSteamLoginFlow.ts', aliases)
);
const { useSteamApiKey } = await import(
  await compileToUrl('../src/hooks/useSteamApiKey.ts', aliases)
);
const { useSteamWebApiStatusState } = await import(
  await compileToUrl('../src/hooks/useSteamWebApiStatus.ts', {
    ...aliases,
    '@hooks/useReconnectRefetch': aliases['./useReconnectRefetch']
  })
);
const setup = (changes = {}) => {
  const state = {
    auth: {
      authenticationEnabled: true,
      authMode: 'authenticated',
      accountId: 'a',
      sessionId: 'session-a',
      isLoading: false
    },
    status: {
      canManage: true,
      canSignIn: true,
      canCancel: false,
      canLogout: false,
      isAuthenticated: false,
      attemptId: null
    },
    keyStatus: { canManage: true },
    keyError: null,
    sequence: 0,
    calls: [],
    api: {},
    ...changes
  };
  for (const platform of ['Epic', 'Xbox']) {
    state.api[`get${platform}MappingAuthStatus`] = async () => state.status;
    state.api[`start${platform}MappingLogin`] = async (signal, request) => {
      state.calls.push(['start', platform, request, signal]);
      state.status = {
        ...state.status,
        canSignIn: false,
        canCancel: true,
        attemptId: request.attemptId,
        loginInProgress: true
      };
      return {
        attemptId: request.attemptId,
        expiresAtUtc: '2030-01-01T00:00:00Z',
        authorizationUrl: 'https://example.test/auth',
        userCode: 'ABC-123',
        verificationUri: 'https://example.test/auth'
      };
    };
    state.api[`cancel${platform}MappingLogin`] = async (id) => {
      state.calls.push(['cancel', platform, id]);
    };
  }
  state.api.completeEpicMappingAuth = async (code, signal, id) => {
    state.calls.push(['complete', code, id, signal]);
  };
  state.api.getJsonFetchOptions = (body, options) => ({ ...options, body: JSON.stringify(body) });
  state.api.getFetchOptions = (options = {}) => options;
  state.api.handleResponse = ApiService.handleResponse;
  state.api.assertIntegrationAccess = ApiService.assertIntegrationAccess;
  state.api.cancelSteamLogin = async (id) => {
    state.calls.push(['cancel', 'Steam', id]);
  };
  state.api.testSteamApiKey = async () => ({ valid: true });
  state.api.saveSteamApiKey = async (key) => {
    state.calls.push(['save', key]);
  };
  globalThis.integrationTest = state;
  return state;
};
const mount = async (hook) => {
  const component = createComponent();
  let value;
  const render = () => (value = component.render(hook));
  render();
  await settle();
  render();
  return { render, read: () => value, unmount: () => component.unmount() };
};

/**
 * The Steam dialog with the real wait hook: a hub whose events the test emits, and the real reconnect hook, so a lost
 * sign-in answer is decided by a push, a reconnect or the attempt's own deadline and by nothing that repeats.
 */
const hubUrl = moduleUrl(`
const handlers = new Map();
const hub = {
  on(event, handler) { handlers.set(event, [...(handlers.get(event) ?? []), handler]); },
  off(event, handler) { handlers.set(event, (handlers.get(event) ?? []).filter((entry) => entry !== handler)); }
};
globalThis.hubEmit = (event, payload) => (handlers.get(event) ?? []).slice().forEach((handler) => handler(payload));
export const useSignalR = () => { hub.isConnected = globalThis.hubConnected; return hub; };
`);
const waitingAliases = {
  ...aliases,
  '@contexts/SignalRContext/useSignalR': hubUrl,
  './useReconnectRefetch': await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
    react: reactUrl
  })
};
waitingAliases['./useSignInEndingWait'] = await compileToUrl(
  '../src/hooks/useSignInEndingWait.ts',
  waitingAliases
);
const { useSteamLoginFlow: useWaitingSteamLoginFlow } = await import(
  await compileToUrl('../src/hooks/useSteamLoginFlow.ts', waitingAliases)
);

// Moved from `test-sign-in-failure-gone-once-signed-in.mjs`, down to the end of `steamStatus`.
// Epic on the hub whose events the test sends, as the Steam flow in `loseSteamAnswer` is.
const { useEpicMappingAuth: useWaitingEpicMappingAuth } = await import(
  await compileToUrl('../src/hooks/useEpicMappingAuth.ts', waitingAliases)
);
// Steam through the hook its dialogs draw, so the sign-in state its context holds reaches the flow as it ships.
const { useSteamAuthentication } = await import(
  await compileToUrl('../src/hooks/useSteamAuthentication.ts', {
    './useSteamLoginFlow': await compileToUrl('../src/hooks/useSteamLoginFlow.ts', waitingAliases),
    '@contexts/useAuth': waitingAliases['@contexts/useAuth'],
    '@contexts/useSteamAuth': moduleUrl('export const useSteamAuth = () => globalThis.steamSignIn;')
  })
);

/** The Epic and Xbox status answer once the account is saved and the attempt is over. */
const mappingSignedIn = (attemptId) => ({
  canManage: true,
  canSignIn: false,
  canCancel: false,
  canLogout: true,
  isAuthenticated: true,
  attemptId: null,
  loginEnding: { attemptId, status: 'completed', stageKey: 'signalr.epicMapping.completed' }
});

/** A start answer whose window ends `windowMs` from now, so the dialog's own deadline falls inside the test. */
const startEndingIn = (server, platform, windowMs) => {
  const start = server.api[`start${platform}MappingLogin`];
  server.api[`start${platform}MappingLogin`] = async (signal, request) => ({
    ...(await start(signal, request)),
    expiresAtUtc: new Date(Date.now() + windowMs).toISOString()
  });
};

/**
 * The Steam sign-in context as `SteamAuthContext` publishes it: `access` holds the whole status answer the provider
 * read, and the mode says whether the account is signed in. `refreshSteamAuth` reads what `steam.saved` says; while
 * `steam.readsFail` is set its read fails, and the context drops the access and holds the error, as `SteamAuthContext`
 * does.
 */
const steamContext = (steam) => {
  const context = {
    username: '',
    isLoading: false,
    revision: 0,
    error: null,
    setSteamAuthMode: () => undefined,
    setUsername: () => undefined,
    refreshSteamAuth: async () => {
      Object.assign(
        context,
        steam.readsFail
          ? { steamAuthMode: 'anonymous', access: null, error: 'Failed to fetch' }
          : { ...steamStatus(steam.saved), error: null }
      );
    },
    ...steamStatus(false)
  };
  return context;
};
const steamStatus = (saved) =>
  saved
    ? {
        steamAuthMode: 'authenticated',
        username: 'steam',
        access: {
          mode: 'authenticated',
          isAuthenticated: true,
          username: 'steam',
          canManage: true,
          canSignIn: false,
          canLogout: true,
          canCancel: false,
          canRecover: false
        }
      }
    : { steamAuthMode: 'anonymous', access: { canManage: true, canSignIn: true } };

/**
 * A Steam dialog whose sign-in answer was lost; `reads` are the status answers in the order they are asked (a function
 * entry gets the read's fetch options and holds it until its promise settles). `refreshes()` counts the sign-in status reads the
 * dialog asks of its owner. `useLogin` is the hook drawn with the dialog's options; it is the Steam sign-in flow itself
 * unless a test draws the hook that wraps it.
 */
const loseSteamAnswer = async (t, reads, useLogin = useWaitingSteamLoginFlow) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  setup();
  globalThis.hubConnected = true;
  const statusUrls = [];
  const fetchUrls = [];
  let refreshCount = 0;
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (url, options) => {
    fetchUrls.push(url);
    if (!url.startsWith('/api/steam-auth/status')) throw new TypeError('Failed to fetch');
    statusUrls.push(url);
    const body = reads.shift();
    if (typeof body === 'function') return body(options);
    if (body === null) throw new TypeError('Failed to fetch');
    return new Response(JSON.stringify(body));
  };
  const successes = [];
  const view = await mount(() =>
    useLogin({
      loginUrl: '/login',
      onSuccess: (message) => successes.push(message),
      integration: {
        identity: 'a',
        access: { canManage: true, canSignIn: true },
        refresh: async () => {
          refreshCount += 1;
        }
      }
    })
  );
  view.read().actions.setUsername('steam');
  view.read().actions.setPassword('password');
  view.render();
  await view.read().actions.handleAuthenticate();
  view.render();
  return {
    view,
    statusUrls,
    fetchUrls,
    successes,
    refreshes: () => refreshCount,
    restore: () => {
      view.unmount();
      globalThis.fetch = originalFetch;
    }
  };
};

export {
  ApiError,
  ApiService,
  aliases,
  getIntegrationReasonKey,
  integrationReasonKeys,
  loseSteamAnswer,
  mappingSignedIn,
  mount,
  setup,
  startEndingIn,
  steamContext,
  useEpicMappingAuth,
  useSteamApiKey,
  useSteamAuthentication,
  useSteamLoginFlow,
  useSteamWebApiStatusState,
  useWaitingEpicMappingAuth,
  useXboxMappingAuth,
  waitingAliases
};
