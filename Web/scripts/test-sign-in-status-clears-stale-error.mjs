import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { createComponent, hookStore, reactUrl, turn } from './component-hooks.mjs';
import { elementsIn, retryOn, textsIn, withStubs } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { waitFor } from './tab-page.mjs';
import { compileToUrl, make, moduleUrl } from './transpile-module.mjs';

/**
 * When the final status read after a sign-in fails or hits its deadline, the hook records an
 * expired-attempt error. If a later status read confirms the account is signed in, that stale
 * error must clear in every integration sign-in hook and in the setup steps that mirror onError,
 * while a definitive refusal on "Sign in again" for an already signed-in account must stay on
 * screen even across a transient status-read failure.
 */

const hubHandlers = new Map();
const signalRState = { isConnected: true };
globalThis.__staleErrHub = {
  handlers: hubHandlers,
  state: signalRState,
  emit(event, detail) {
    for (const handler of [...(hubHandlers.get(event) ?? [])]) handler(detail);
  },
  reset() {
    hubHandlers.clear();
    signalRState.isConnected = true;
  }
};

const apiState = {
  epicStatus: null,
  epicStatusFail: false,
  epicCodeFail: false,
  xboxStatus: null,
  xboxStatusFail: false,
  xboxExpiresAtUtc: null
};
globalThis.__staleErrApi = apiState;

const apiUrl = moduleUrl(`
export default {
  getEpicMappingAuthStatus: async () => {
    const s = globalThis.__staleErrApi;
    if (s.epicStatusFail) throw new Error('status unreachable');
    return s.epicStatus;
  },
  startEpicMappingLogin: async (_signal, req) => ({
    attemptId: req.attemptId,
    authorizationUrl: 'https://epic.test/auth',
    expiresAtUtc: new Date(Date.now() + 250).toISOString()
  }),
  completeEpicMappingAuth: async () => {
    if (globalThis.__staleErrApi.epicCodeFail) throw new Error('network lost');
    return { success: true };
  },
  cancelEpicMappingLogin: async () => {},
  getXboxMappingAuthStatus: async () => {
    const s = globalThis.__staleErrApi;
    if (s.xboxStatusFail) throw new Error('status unreachable');
    return s.xboxStatus;
  },
  startXboxMappingLogin: async (_signal, req) => {
    if (globalThis.__staleErrApi.xboxStatus) {
      globalThis.__staleErrApi.xboxStatus = {
        ...globalThis.__staleErrApi.xboxStatus,
        attemptId: req.attemptId,
        canSignIn: false
      };
    }
    return {
      attemptId: req.attemptId,
      userCode: 'XYZ-999',
      verificationUri: 'https://xbox.test/link',
      expiresAtUtc: globalThis.__staleErrApi.xboxExpiresAtUtc ?? new Date(Date.now() + 20).toISOString()
    };
  },
  cancelXboxMappingLogin: async () => {},
  cancelSteamLogin: async () => {},
  getJsonFetchOptions: (_body, options) => options,
  getFetchOptions: () => ({}),
  handleResponse: async (response) => {
    const body = await response.json();
    if (!response.ok) throw new (globalThis.__StaleErrApiError)(body);
    return body;
  }
};
`);

const apiErrorUrl = moduleUrl(
  'const ApiError = class extends Error { constructor(body) { super(body?.error ?? "request failed"); this.body = body; } }; globalThis.__StaleErrApiError = ApiError; export { ApiError };'
);
await import(apiErrorUrl);

const hubUrl = moduleUrl(`
const hub = {
  get isConnected() {
    return globalThis.__staleErrHub.state.isConnected;
  },
  on(event, handler) {
    const list = globalThis.__staleErrHub.handlers.get(event) ?? [];
    globalThis.__staleErrHub.handlers.set(event, [...list, handler]);
  },
  off(event, handler) {
    const list = globalThis.__staleErrHub.handlers.get(event) ?? [];
    globalThis.__staleErrHub.handlers.set(event, list.filter((h) => h !== handler));
  }
}; export const useSignalR = () => hub;
`);

const aliases = {
  react: reactUrl,
  'react-i18next': moduleUrl(
    'const translation = { t: (key) => key }; export const useTranslation = () => translation;'
  ),
  '@contexts/SignalRContext/useSignalR': hubUrl,
  '@services/api.service': apiUrl,
  '@services/apiError': apiErrorUrl,
  '@contexts/useAuth': moduleUrl(
    "const auth = { authenticationEnabled: false, authMode: 'authenticated', accountId: 'a', sessionId: 's1', isLoading: false }; export const useAuth = () => auth;"
  ),
  '@contexts/notifications': moduleUrl(
    'const n = { addNotification() {} }; export const useNotifications = () => n;'
  ),
  './useErrorHandler': moduleUrl(
    'const h = { notifyError() {} }; export const useErrorHandler = () => h;'
  ),
  '@utils/error': moduleUrl(
    'export const getErrorMessage = (error) => error.message; export const getChangeErrorMessage = getErrorMessage;'
  ),
  '@utils/uuid': moduleUrl("let n = 0; export const createUuid = () => 'attempt-' + (++n);"),
  '@utils/saveQueue': moduleUrl('export const SAVE_TIMEOUT_MS = 30000;'),
  '@components/modals/auth/accessReason': await compileToUrl(
    '../src/components/modals/auth/accessReason.ts',
    {
      '../../../types': moduleUrl(
        "export const getIntegrationReasonKey = (reason) => 'reason.' + reason;"
      )
    }
  ),
  './useEpicMappingRun': moduleUrl(
    'const clear = () => {}; const run = { phase: "none", percent: 0, stageKey: null, context: null }; export const useEpicMappingRun = () => ({ run, clear });'
  ),
  './loginAttemptTimeout': await compileToUrl('../src/hooks/loginAttemptTimeout.ts')
};
aliases['./useReconnectRefetch'] = await compileToUrl('../src/hooks/useReconnectRefetch.ts', {
  react: reactUrl
});
aliases['./useNewestRead'] = await compileToUrl('../src/hooks/useNewestRead.ts', {
  react: reactUrl
});
aliases['./useTimeoutCallback'] = await compileToUrl('../src/hooks/useTimeoutCallback.ts', {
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

test('Epic sign-in clears stale attemptExpired error once a later status read shows signed in', async () => {
  globalThis.__staleErrHub.reset();
  apiState.epicStatus = { isAuthenticated: false, canSignIn: true, canManage: true };
  apiState.epicStatusFail = false;
  apiState.epicCodeFail = true;

  const component = createComponent();
  const draw = () => component.render(() => useEpicMappingAuth());
  draw();
  await turn();
  draw();
  const view = { draw, unmount: () => component.unmount() };
  try {
    await view.draw().startLogin();
    view.draw();
    view.draw().actions.setAuthorizationCode('code-123');
    view.draw();

    // Code reply is lost, initial ending check returns still pending, so hook waits on IntegrationLoginEnded.
    const attemptId = view.draw().state.attemptId;
    apiState.epicStatus = { isAuthenticated: false, canSignIn: false, canManage: true, attemptId };
    await view.draw().actions.handleAuthenticate();
    view.draw();
    assert.equal(view.draw().state.awaitingEnding, true);

    // Ending event arrives while the status GET fails -> hook ends with attemptExpired.
    apiState.epicStatusFail = true;
    globalThis.__staleErrHub.emit('IntegrationLoginEnded', { attemptId });
    await turn();
    view.draw();
    assert.equal(view.draw().state.error, 'errors.integration.attemptExpired');

    // Later status read succeeds and shows the account signed in -> stale error clears.
    apiState.epicStatusFail = false;
    apiState.epicStatus = { isAuthenticated: true, canManage: true, canSignIn: false };
    await view.draw().refreshStatus();
    view.draw();
    assert.equal(view.draw().state.error, null);
  } finally {
    view.unmount();
  }
});

test('Xbox sign-in clears stale attemptExpired error on a later signed-in status read and does not call onSuccess at deadline', async () => {
  globalThis.__staleErrHub.reset();
  apiState.xboxStatus = { isAuthenticated: false, canSignIn: true, canManage: true };
  apiState.xboxStatusFail = false;
  apiState.xboxExpiresAtUtc = new Date(Date.now() + 25).toISOString();

  const component = createComponent();
  const draw = () => component.render(() => useXboxMappingAuth());
  draw();
  await turn();
  draw();
  const view = { draw, unmount: () => component.unmount() };
  try {
    await view.draw().startLogin();
    view.draw();
    assert.equal(view.draw().state.needsDeviceCode, true);

    // Deadline fires while status read fails -> hook sets attemptExpired.
    apiState.xboxStatusFail = true;
    await waitFor(
      () => view.draw().state.error === 'errors.integration.attemptExpired',
      'the expired Xbox attempt did not show attemptExpired'
    );
    await turn();
    view.draw();
    assert.equal(view.draw().state.error, 'errors.integration.attemptExpired');

    // Later status read succeeds and shows signed in -> stale error clears.
    apiState.xboxStatusFail = false;
    apiState.xboxStatus = { isAuthenticated: true, canManage: true, canSignIn: false };
    await view.draw().refreshStatus();
    view.draw();
    assert.equal(view.draw().state.error, null);
  } finally {
    view.unmount();
  }

  // Already signed-in user lets "Sign in again" device code expire -> onSuccess must NOT fire.
  globalThis.__staleErrHub.reset();
  let successCalls = 0;
  apiState.xboxStatus = { isAuthenticated: true, canSignIn: true, canManage: true };
  apiState.xboxStatusFail = false;
  apiState.xboxExpiresAtUtc = new Date(Date.now() + 25).toISOString();

  const retryComponent = createComponent();
  const retryDraw = () =>
    retryComponent.render(() => useXboxMappingAuth({ onSuccess: () => (successCalls += 1) }));
  retryDraw();
  await turn();
  retryDraw();
  const retryView = { draw: retryDraw, unmount: () => retryComponent.unmount() };
  try {
    await retryView.draw().startLogin();
    retryView.draw();
    await new Promise((resolve) => setTimeout(resolve, 60));
    await turn();
    retryView.draw();
    assert.equal(successCalls, 0, 'expired retry must not call onSuccess from old signed-in state');
  } finally {
    retryView.unmount();
  }
});

test('Steam sign-in clears stale attemptExpired error on signed-in status and preserves wrong-password error across a failed status read', async () => {
  globalThis.__staleErrHub.reset();
  const originalFetch = globalThis.fetch;
  try {
    // Part A: not signed in -> lost reply -> failed final read -> later signed-in status clears error.
    let integration = {
      identity: 'id-1',
      access: { canSignIn: true, canManage: true },
      isAuthenticated: false,
      statusError: null,
      revision: 1,
      refresh: async () => undefined
    };
    const component = createComponent();
    const draw = () =>
      component.render(() => useSteamLoginFlow({ loginUrl: '/api/steam-auth/login', integration }));
    draw();
    await turn();
    draw();
    const view = { draw, unmount: () => component.unmount() };
    try {
      view.draw().actions.setUsername('user');
      view.draw().actions.setPassword('pass');
      view.draw();

      let statusCall = 0;
      globalThis.fetch = async (url) => {
        if (String(url).startsWith('/api/steam-auth/login')) {
          throw new Error('connection dropped');
        }
        statusCall += 1;
        // Call 1 (readLostAnswer) enters endingWait; Call 2 (useSignInEndingWait mount) updates deadline to 25ms.
        if (statusCall <= 2) {
          return {
            ok: true,
            json: async () => ({
              canSignIn: false,
              canManage: true,
              attemptId: view.draw().state.attemptId,
              loginExpiresAtUtc: new Date(Date.now() + 25).toISOString()
            })
          };
        }
        throw new Error('status unreachable');
      };

      await view.draw().actions.handleAuthenticate();
      view.draw();
      await turn();
      view.draw();
      await waitFor(
        () => view.draw().state.error === 'errors.integration.attemptExpired',
        'the expired Steam attempt did not show attemptExpired'
      );
      await turn();
      view.draw();
      assert.equal(view.draw().state.error, 'errors.integration.attemptExpired');

      integration = {
        ...integration,
        access: { canSignIn: false, canManage: true },
        isAuthenticated: true,
        statusError: null,
        revision: 2
      };
      view.draw();
      await turn();
      view.draw();
      assert.equal(view.draw().state.error, null);
    } finally {
      view.unmount();
    }

    // Part B: already signed in -> wrong password on "Sign in again" -> failed status read ->
    // good status read -> wrong-password error must stay shown.
    let retryIntegration = {
      identity: 'id-2',
      access: { canSignIn: true, canManage: true },
      isAuthenticated: true,
      statusError: null,
      revision: 1,
      refresh: async () => undefined
    };
    const retryComponent = createComponent();
    const retryDraw = () =>
      retryComponent.render(() =>
        useSteamLoginFlow({ loginUrl: '/api/steam-auth/login', integration: retryIntegration })
      );
    retryDraw();
    await turn();
    retryDraw();
    const retryView = { draw: retryDraw, unmount: () => retryComponent.unmount() };
    try {
      retryView.draw().actions.setUsername('user');
      retryView.draw().actions.setPassword('wrong');
      retryView.draw();

      globalThis.fetch = async () => ({
        ok: false,
        clone() {
          return this;
        },
        json: async () => ({ stageKey: 'errors.steam.invalidPassword', error: 'Invalid password' })
      });

      await retryView.draw().actions.handleAuthenticate();
      retryView.draw();
      assert.equal(retryView.draw().state.error, 'errors.steam.invalidPassword');

      // Transient failed status read (context sets steamAuthMode to anonymous and access to null).
      retryIntegration = {
        ...retryIntegration,
        access: null,
        isAuthenticated: false,
        statusError: 'network down',
        revision: 2
      };
      retryView.draw();
      await turn();
      retryView.draw();
      assert.equal(retryView.draw().state.error, 'errors.steam.invalidPassword');

      // Subsequent good status read returns the existing signed-in state.
      retryIntegration = {
        ...retryIntegration,
        access: { canSignIn: true, canManage: true },
        isAuthenticated: true,
        statusError: null,
        revision: 3
      };
      retryView.draw();
      await turn();
      retryView.draw();
      assert.equal(
        retryView.draw().state.error,
        'errors.steam.invalidPassword',
        'wrong-password error must survive a transient failed status read on Sign in again'
      );
    } finally {
      retryView.unmount();
    }
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test('EpicAuthStep and XboxAuthStep clear their local error copy when authStatus confirms signed in', async () => {
  for (const [file, name, hookName, extraState] of [
    [
      'src/components/initialization/steps/EpicAuthStep.tsx',
      'EpicAuthStep',
      'useEpicMappingAuth',
      {
        needsAuthorizationCode: true,
        authorizationUrl: 'https://epic.test/auth',
        authorizationCode: 'abc'
      }
    ],
    [
      'src/components/initialization/steps/XboxAuthStep.tsx',
      'XboxAuthStep',
      'useXboxMappingAuth',
      {}
    ]
  ]) {
    const { hooks, draw, unmount } = hookStore();
    let reportError;
    let currentAuthStatus = null;
    const Step = make(
      file,
      name,
      withStubs(file, {
        React: { ...React, ...hooks },
        ...hooks,
        useTranslation: () => ({ t: (key) => key }),
        failedAttempt,
        useRetry: retryOn(hooks),
        [hookName]: ({ onError }) => {
          reportError = onError;
          return {
            state: { canAuthenticate: true, loading: false, ...extraState },
            actions: { handleAuthenticate: async () => false, resetAuthForm: () => undefined },
            startLogin: async () => false,
            cancelLogin: async () => undefined,
            authStatus: currentAuthStatus,
            identity: 'account-a',
            refreshStatus: async () => undefined
          };
        }
      })
    );
    const renderStep = () =>
      draw(() => Step({ onComplete: () => undefined, onSkip: () => undefined }));

    try {
      let tree = renderStep();
      reportError('errors.integration.attemptExpired');
      tree = renderStep();
      assert.deepEqual(
        textsIn(elementsIn(tree).filter((el) => el.type.name === 'Alert')),
        ['errors.integration.attemptExpired'],
        `${name} should show its error Alert before sign-in`
      );

      // Account becomes signed in (for Epic, needsAuthorizationCode stays true so State 2 still draws).
      currentAuthStatus = { isAuthenticated: true, canManage: true };
      tree = renderStep();
      await turn();
      tree = renderStep();
      assert.deepEqual(
        textsIn(elementsIn(tree).filter((el) => el.type.name === 'Alert')),
        [],
        `${name} must clear its local error Alert once authStatus confirms signed in`
      );
    } finally {
      unmount();
    }
  }
});
