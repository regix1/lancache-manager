import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import {
  challenge,
  deferred,
  logoutOf,
  messages,
  persistent,
  persistentCodeStep,
  sendCode
} from './login-hook-drivers.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { compileToUrl, MemoryStorage, moduleUrl } from './transpile-module.mjs';

/**
 * A sign-in dialog draws its last failure under the attempt's status line. A retry keeps that
 * failure on screen while the new attempt runs: the answer that moves the sign-in on clears it, a
 * new failure replaces it. Each hook is run for real, with the server answer held until the test
 * chooses how it ends.
 */

const server = { start: null, code: null, steam: null, cancel: null };
globalThis.__signInServer = server;

const apiUrl = moduleUrl(`
const server = globalThis.__signInServer;
const answer = async (held) => {
  const outcome = await held.promise;
  if (outcome instanceof Error) throw outcome;
  return outcome;
};
export default {
  getXboxMappingAuthStatus: async () => ({ canSignIn: true, canManage: true }),
  startXboxMappingLogin: async (_signal, request) => ({ ...(await answer(server.start)), attemptId: request.attemptId }),
  cancelXboxMappingLogin: async () => {},
  getEpicMappingAuthStatus: async () => ({ canSignIn: true, canManage: true }),
  startEpicMappingLogin: async (_signal, request) => ({ ...(await answer(server.start)), attemptId: request.attemptId }),
  completeEpicMappingAuth: async () => answer(server.code),
  cancelEpicMappingLogin: async () => {},
  getJsonFetchOptions: (_body, options) => options,
  getFetchOptions: () => ({}),
  handleResponse: async (response) => {
    const body = await response.json();
    if (!response.ok) throw new (globalThis.__SignInApiError)(body);
    return body;
  }
};
`);
const apiErrorUrl = moduleUrl(
  'export class ApiError extends Error { constructor(body) { super(body?.error); this.body = body; } } globalThis.__SignInApiError = ApiError;'
);
await import(apiErrorUrl);
const hubUrl = moduleUrl(`
const hub = { isConnected: true, on() {}, off() {} };
export const useSignalR = () => hub;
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
    "const auth = {authenticationEnabled:false,authMode:'authenticated',accountId:'a',sessionId:'a',isLoading:false}; export const useAuth = () => auth;"
  ),
  '@contexts/notifications': moduleUrl(
    'const notifications = { addNotification() {} }; export const useNotifications = () => notifications;'
  ),
  './useErrorHandler': moduleUrl(
    'const handler = { notifyError() {} }; export const useErrorHandler = () => handler;'
  ),
  '@utils/error': moduleUrl(
    'export const getErrorMessage = (error) => error.message; export const getChangeErrorMessage = getErrorMessage;'
  ),
  '@utils/uuid': moduleUrl("export const createUuid = () => 'attempt-a';"),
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
const { useXboxMappingAuth } = await import(
  await compileToUrl('../src/hooks/useXboxMappingAuth.ts', aliases)
);
const { useEpicMappingAuth } = await import(
  await compileToUrl('../src/hooks/useEpicMappingAuth.ts', aliases)
);
const { useSteamLoginFlow } = await import(
  await compileToUrl('../src/hooks/useSteamLoginFlow.ts', aliases)
);

/** Draws a hook, settles its status read, and hands back a reader of its latest draw. */
const mount = async (useHook) => {
  const component = createComponent();
  const draw = () => component.render(useHook);
  draw();
  await turn();
  draw();
  return { draw, unmount: () => component.unmount() };
};

/** Starts an attempt whose answer is held, and returns the hold and the running call. */
const holdStart = (key, run) => {
  server[key] = deferred();
  return { held: server[key], running: run() };
};

for (const [name, useHook, startedField] of [
  ['Xbox', () => useXboxMappingAuth(), 'needsDeviceCode'],
  ['Epic', () => useEpicMappingAuth(), 'needsAuthorizationCode']
]) {
  const firstFailure = async () => {
    const dialog = await mount(useHook);
    const { held, running } = holdStart('start', () => dialog.draw().startLogin());
    held.resolve(new Error('first failure'));
    await running;
    assert.equal(dialog.draw().state.error, 'first failure');
    return dialog;
  };
  const startAnswer = {
    userCode: 'ABC-123',
    verificationUri: 'https://aka.ms/link',
    authorizationUrl: 'https://epic.example/auth',
    expiresAtUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString()
  };

  test(`a ${name} sign-in started again keeps the last failure until the start answers, and its answer clears it`, async () => {
    const dialog = await firstFailure();
    const { held, running } = holdStart('start', () => dialog.draw().actions.handleAuthenticate());
    await turn();
    const waiting = dialog.draw().state;
    assert.equal(waiting.loading, true);
    assert.equal(waiting.error, 'first failure', 'the failure stays while the new start runs');
    held.resolve(startAnswer);
    await running;
    const started = dialog.draw().state;
    assert.equal(started[startedField], true);
    assert.equal(started.error, null);
    dialog.unmount();
  });

  test(`a ${name} sign-in started again that fails too shows the new failure in place of the old one`, async () => {
    const dialog = await firstFailure();
    const { held, running } = holdStart('start', () => dialog.draw().actions.handleAuthenticate());
    await turn();
    assert.equal(dialog.draw().state.error, 'first failure');
    held.resolve(new Error('second failure'));
    await running;
    assert.equal(dialog.draw().state.error, 'second failure');
    dialog.unmount();
  });

  test(`closing a ${name} sign-in dialog clears its failure`, async () => {
    const dialog = await firstFailure();
    dialog.draw().actions.cancelPendingRequest();
    assert.equal(dialog.draw().state.error, null);
    dialog.unmount();
  });
}

test('an Epic sign-in Retry keeps the last failure while it waits to start again', async () => {
  const dialog = await mount(() => useEpicMappingAuth());
  const first = holdStart('start', () => dialog.draw().startLogin());
  first.held.resolve(new Error('first failure'));
  await first.running;
  server.start = deferred();
  dialog.draw().actions.retryLogin();
  await turn();
  assert.equal(dialog.draw().state.error, 'first failure', 'the Retry click keeps the failure');
  server.start.resolve(new Error('second failure'));
  await turn();
  await turn();
  assert.equal(dialog.draw().state.error, 'second failure');
  dialog.unmount();
});

const steamDialog = async () => {
  globalThis.fetch = async () => {
    const outcome = await server.steam.promise;
    if (outcome instanceof Error) throw outcome;
    return outcome;
  };
  const dialog = await mount(() => useSteamLoginFlow({ loginUrl: '/api/steam-auth/login' }));
  const submit = () => {
    dialog.draw().actions.setUsername('user');
    dialog.draw().actions.setPassword('password');
    return holdStart('steam', () => dialog.draw().actions.handleAuthenticate());
  };
  const first = submit();
  first.held.resolve(reply(401, { stageKey: 'steam.refused.first' }));
  await first.running;
  assert.equal(dialog.draw().state.error, 'steam.refused.first');
  return { dialog, submit };
};

test('a Steam sign-in sent again keeps the last failure until it answers, and a code ask clears it', async () => {
  const { dialog, submit } = await steamDialog();
  const { held, running } = submit();
  await turn();
  assert.equal(dialog.draw().state.loading, true);
  assert.equal(dialog.draw().state.error, 'steam.refused.first');
  held.resolve(reply(200, { requiresTwoFactor: true }));
  await running;
  const asked = dialog.draw().state;
  assert.equal(asked.needsTwoFactor, true);
  assert.equal(asked.error, null);
  dialog.unmount();
});

test('a Steam sign-in sent again that is refused too shows the new reason', async () => {
  const { dialog, submit } = await steamDialog();
  const { held, running } = submit();
  await turn();
  assert.equal(dialog.draw().state.error, 'steam.refused.first');
  held.resolve(reply(401, { stageKey: 'steam.refused.second' }));
  await running;
  assert.equal(dialog.draw().state.error, 'steam.refused.second');
  dialog.unmount();
});

test('a refused Steam email code keeps the email box and shows why', async () => {
  const { dialog, submit } = await steamDialog();
  const asked = submit();
  asked.held.resolve(reply(200, { requiresEmailCode: true, attemptId: 'attempt-a' }));
  await asked.running;
  assert.equal(dialog.draw().state.needsEmailCode, true);
  dialog.draw().actions.setEmailCode('WRONG');
  const refused = submit();
  refused.held.resolve(
    reply(400, {
      stageKey: 'modals.steamAuth.errors.emailCodeRejected',
      requiresEmailCode: true,
      attemptId: 'attempt-a'
    })
  );
  await refused.running;
  const { state } = dialog.draw();
  assert.equal(state.error, 'modals.steamAuth.errors.emailCodeRejected');
  assert.equal(state.needsEmailCode, true);
  assert.equal(state.needsTwoFactor, false);
  assert.equal(state.useManualCode, false);
  dialog.unmount();
});

/** A prefill sign-in at its code step whose first code send failed. */
const pageCodeStep = async () => {
  const flow = await persistent(new MemoryStorage());
  const page = await flow.sessionDriver();
  flow.startReply = async () => ({ ...challenge('code-1', '2fa'), sessionId: 'page' });
  await page.logIn();
  assert.equal(page.render().state.needsTwoFactor, true);
  flow.provide = async () => {
    throw new Error('could not reach');
  };
  await sendCode(page, '2fa');
  assert.equal(page.render().state.error, 'could not reach');
  return { flow, page };
};

test('a prefill code sent again keeps the last failure until the daemon asks again, which replaces it', async () => {
  const { flow, page } = await pageCodeStep();
  try {
    const sent = deferred();
    flow.provide = () => sent.promise;
    const running = sendCode(page, '2fa');
    await turn();
    assert.equal(page.render().state.loading, true);
    assert.equal(
      page.render().state.error,
      'could not reach',
      'the failure stays while the code goes'
    );
    sent.resolve();
    await turn();
    page.prompt(challenge('code-2', '2fa'));
    await running;
    assert.equal(
      page.render().state.error,
      'modals.steamAuth.errors.codeRejected',
      'a new ask says the code was refused'
    );
  } finally {
    flow.close();
  }
});

test('a prefill code sent again that fails too shows the new failure', async () => {
  const { flow, page } = await pageCodeStep();
  try {
    const sent = deferred();
    flow.provide = () => sent.promise;
    const running = sendCode(page, '2fa');
    await turn();
    assert.equal(page.render().state.error, 'could not reach');
    sent.resolve();
    await turn();
    page.prompt({ ...challenge('code-2', '2fa'), expiresAt: 'invalid' });
    await running;
    assert.equal(page.render().state.error, 'prefill.auth.errors.noChallenge');
  } finally {
    flow.close();
  }
});

test('a persistent code sent again keeps the last failure until the next ask, which replaces it', async () => {
  const flow = await persistentCodeStep();
  try {
    const sent = deferred();
    flow.provide = () => sent.promise;
    const running = sendCode(flow, '2fa');
    await turn();
    assert.equal(flow.store.getPersistentLoginState('Steam').loading, true);
    assert.equal(
      flow.render().state.error,
      'shown failure',
      'the failure stays while the code goes'
    );
    sent.resolve();
    await turn();
    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: challenge('code-2', '2fa')
    });
    await running;
    assert.equal(
      flow.render().state.error,
      'modals.steamAuth.errors.codeRejected',
      'a new ask says the code was refused'
    );
  } finally {
    flow.close();
  }
});

test('a persistent code sent again that fails shows its own failure', async () => {
  const flow = await persistentCodeStep();
  try {
    const sent = deferred();
    flow.provide = () => sent.promise;
    const running = sendCode(flow, '2fa');
    await turn();
    assert.equal(flow.render().state.error, 'shown failure');
    sent.reject(new Error('code not delivered'));
    await running;
    assert.equal(flow.render().state.error, 'code not delivered');
  } finally {
    flow.close();
  }
});

test('a persistent Cancel keeps the failure while the cancel runs; a refused cancel shows its own reason', async () => {
  const flow = await persistentCodeStep();
  try {
    const canceling = deferred();
    flow.cancel = () => canceling.promise;
    const running = flow.render().actions.cancel();
    await turn();
    assert.equal(
      flow.render().state.error,
      'shown failure',
      'the failure stays while the cancel runs'
    );
    canceling.reject(new Error('offline'));
    await running;
    assert.equal(flow.render().state.error, 'prefill.persistent.loginNotCanceled');
  } finally {
    flow.close();
  }
});

test('a persistent Cancel that goes through clears the failure', async () => {
  const flow = await persistentCodeStep();
  try {
    const canceling = deferred();
    flow.cancel = () => canceling.promise;
    const running = flow.render().actions.cancel();
    await turn();
    assert.equal(flow.render().state.error, 'shown failure');
    canceling.resolve(true);
    await running;
    assert.equal(flow.render().state.error, null);
  } finally {
    flow.close();
  }
});

/** A persistent sign-in of `service` (Xbox, Epic) whose first start failed. */
const persistentStartFailed = async (service) => {
  const flow = await persistent(new MemoryStorage(), service);
  const hook = await flow.platformHook(`../src/hooks/usePersistent${service}Auth.ts`);
  const instance = createComponent();
  const draw = () => instance.render(() => hook[`usePersistent${service}Auth`]());
  flow.startReply = async () => {
    throw new Error('first failure');
  };
  await draw().startLogin();
  assert.equal(draw().state.error, 'first failure');
  return { flow, draw, instance };
};

test('a persistent Xbox start run again keeps the last failure until its device code arrives', async () => {
  const { flow, draw, instance } = await persistentStartFailed('Xbox');
  try {
    const started = deferred();
    flow.startReply = () => started.promise;
    const running = draw().startLogin();
    await turn();
    assert.equal(draw().state.error, 'first failure', 'the failure stays while the start runs');
    started.resolve({ ...challenge('device', 'device-code'), sessionId: 'session' });
    await running;
    assert.equal(draw().state.needsDeviceCode, true);
    assert.equal(draw().state.error, null);
  } finally {
    instance.unmount();
    flow.close();
  }
});

test('a persistent Epic start run again keeps the last failure until its sign-in link arrives', async () => {
  const { flow, draw, instance } = await persistentStartFailed('Epic');
  try {
    const started = deferred();
    flow.startReply = () => started.promise;
    const running = draw().actions.handleAuthenticate();
    await turn();
    assert.equal(draw().state.error, 'first failure', 'the failure stays while the start runs');
    started.resolve({
      ...challenge('link', 'authorization-url'),
      authUrl: 'https://epic.example/auth',
      sessionId: 'session'
    });
    await running;
    assert.equal(draw().state.needsAuthorizationCode, true);
    assert.equal(draw().state.error, null);
  } finally {
    instance.unmount();
    flow.close();
  }
});

test('a persistent Epic start run again that fails too shows the new failure', async () => {
  const { flow, draw, instance } = await persistentStartFailed('Epic');
  try {
    const started = deferred();
    flow.startReply = () => started.promise;
    const running = draw().actions.handleAuthenticate();
    await turn();
    assert.equal(draw().state.error, 'first failure');
    started.reject(new Error('second failure'));
    await running;
    assert.equal(draw().state.error, 'second failure');
  } finally {
    instance.unmount();
    flow.close();
  }
});

test('a Logout during a sign-in keeps its failure while the sign-in is ended, and its success clears it', async () => {
  const flow = await persistentCodeStep();
  try {
    const canceling = deferred();
    flow.cancel = () => canceling.promise;
    const running = logoutOf(flow)('steam');
    await turn();
    assert.equal(
      flow.render().state.error,
      'shown failure',
      'the failure stays while the Logout runs'
    );
    canceling.resolve(true);
    await running;
    assert.equal(flow.render().state.error, null);
  } finally {
    flow.close();
  }
});

test('a Logout whose sign-in cancel fails clears the sign-in failure and reports its own', async () => {
  const flow = await persistentCodeStep();
  try {
    const canceling = deferred();
    flow.cancel = () => canceling.promise;
    const running = logoutOf(flow)('steam');
    await turn();
    assert.equal(flow.render().state.error, 'shown failure');
    canceling.reject(new Error('offline'));
    await assert.rejects(running, { message: 'prefill.persistent.cancelLoginFailed' });
    assert.equal(flow.render().state.error, null, 'the Logout failure replaces it');
  } finally {
    flow.close();
  }
});

test('the open-tab clock ending a sign-in never publishes an empty failure before its own', async () => {
  const flow = await persistentCodeStep();
  try {
    // The cancel goes out inside the ending, between its reset and the clock's own failure.
    const seen = [];
    flow.cancel = async () => {
      seen.push(flow.store.getPersistentLoginState('Steam').error?.text);
      return true;
    };
    flow.store.armPersistentLoginTimeout('Steam', Date.now() - 1, messages);
    await turn();
    assert.deepEqual(
      seen,
      ['shown failure'],
      'the store kept the failure until the clock wrote its own'
    );
    assert.equal(flow.render().state.error, messages.timedOut);
  } finally {
    flow.close();
  }
});

test('a persistent Xbox start run again that fails too shows the new failure', async () => {
  const { flow, draw, instance } = await persistentStartFailed('Xbox');
  try {
    const started = deferred();
    flow.startReply = () => started.promise;
    const running = draw().startLogin();
    await turn();
    assert.equal(draw().state.error, 'first failure');
    started.reject(new Error('second failure'));
    await running;
    assert.equal(draw().state.error, 'second failure');
  } finally {
    instance.unmount();
    flow.close();
  }
});
