import assert from 'node:assert/strict';
import test from 'node:test';
import { signedInAnswer } from './auth-provider-window.mjs';
import { quietConsole, turns } from './component-hooks.mjs';
import { slot } from './failure-attempt.mjs';
import {
  english,
  handlerCalls,
  saveHarness,
  shippedUtils,
  signInDialog
} from './lifted-handlers.mjs';
import { loadAuthService, noAnswer, reply } from './sign-out-auth-service.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  liftConstArrow,
  moduleUrl
} from './transpile-module.mjs';

const errorModuleUrl = await compileTree('../src/utils/error.ts', {
  '@/i18n': moduleUrl('export default { t: (key) => key };')
});
const { isAccountHolder } = await import(
  await compileToUrl('../src/services/auth.service.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };'),
    '@utils/constants': moduleUrl(
      "export const getApiUrl = () => ''; export const APP_EVENTS = { SHOW_TOAST: 'show-toast' };"
    ),
    '@utils/antiforgery': moduleUrl('export const antiforgeryHeaders = () => ({});'),
    '@utils/error': errorModuleUrl,
    '@utils/userInteractionTracker': moduleUrl(
      'export const hasRecentUserInteraction = () => false;'
    ),
    './apiError': moduleUrl(
      'export class ApiError extends Error {} export const assertOk = async (response) => response; export const assertOkOrGone = assertOk;'
    )
  })
);

/**
 * A sign-in write (a sign-in, a guest session, the access settings' Save, the main administrator's
 * first password, removing a login connection) ends at its 10 s deadline when nothing answers it.
 * The server takes no request token for these, so it may still finish the write after the page gave
 * up on it. Each shipped handler that sends one is run with the write answered by its deadline and
 * every status read answered: for a write the server did not finish, the page has to say there was
 * no answer, in the timeout sentence, and read the sign-in state from the server again; for a write
 * the status read confirms, the page does not show it as failed.
 */

const TIMEOUT_TEXT = english('errors.http.timeout');
const NO_ANSWER_TEXT = english('common.errors.changeNoAnswer');

/** What `fetch` rejects with when `AbortSignal.timeout` ends a request nothing answered. */
const deadline = () => {
  throw new DOMException('The operation timed out.', 'TimeoutError');
};

/** Each auth write the service sends, and the address it goes to. */
const WRITES = {
  login: '/api/auth/login',
  configureAccess: '/api/auth/setup',
  setMainAdminPassword: '/api/account-setup/main-admin-password',
  removeLoginService: '/api/auth/login-services/',
  startGuestSession: '/api/auth/guest'
};

const SETUP_READ = 'setup status read';

const AUTH_CONTEXT = 'src/contexts/AuthContext.tsx';
const AUTHENTICATE_TAB = 'src/components/features/auth/AuthenticateTab.tsx';
const AUTHENTICATION_MANAGER = 'src/components/features/management/steam/AuthenticationManager.tsx';
const SIGN_IN_PANE = 'src/components/features/user/SignInPane.tsx';
const ACCESS_SETUP = 'src/components/initialization/AccessSetup.tsx';

/** Every shipped handler that sends an auth write through the auth service, as `<file>#<handler>#<write>`. */
const writeSites = () =>
  handlerCalls({ authService: Object.keys(WRITES) }).map(
    ({ file, handler, method }) => `${file}#${handler}#${method}`
  );

/**
 * How each handler is run. `run` gets the shipped auth service, the stand-in for the provider's
 * status read (`reread`), the setup status read and the resolver for left-out names, and returns
 * the failure the page shows, or null when the handler reports a sign-in that went through.
 * `setupRead` marks the access settings, which also show the setup state.
 */
const CASES = {
  [`${AUTH_CONTEXT}#login#login`]: {
    run: async ({ authService, reread, utils }) => {
      const login = bindLifted(
        liftConstArrow(AUTH_CONTEXT, 'login'),
        { authService, fetchAuth: reread, refreshAuth: reread, isAccountHolder },
        {},
        utils
      );
      const result = await login('key', 'admin', 'Password-1');
      return result.success ? null : result.message;
    },
    mayGoThrough: true
  },
  [`${AUTH_CONTEXT}#startGuestSession#startGuestSession`]: {
    run: async ({ authService, reread, utils }) => {
      const startGuestSession = bindLifted(
        liftConstArrow(AUTH_CONTEXT, 'startGuestSession'),
        { authService, fetchAuth: reread, refreshAuth: reread, isAccountHolder },
        {},
        utils
      );
      const result = await startGuestSession();
      return result.success ? null : result.message;
    },
    mayGoThrough: true
  },
  [`${AUTHENTICATE_TAB}#handleAuthenticate#login`]: {
    run: async ({ authService, reread, utils }) => {
      const failure = slot(null);
      const handleAuthenticate = bindLifted(
        liftConstArrow(AUTHENTICATE_TAB, 'handleAuthenticate'),
        {
          authenticateInProgressRef: { current: false },
          accountMode: 'apiKeyPassword',
          apiKey: 'key',
          username: 'admin',
          password: 'Password-1',
          setAuthError: failure.set,
          setLoading: () => undefined,
          authService,
          refreshAuth: reread,
          isAccountHolder,
          setTimeout: () => undefined,
          notifySuccess: () => undefined,
          notifyError: () => undefined,
          setApiKey: () => undefined,
          setUsername: () => undefined,
          setPassword: () => undefined,
          t: english
        },
        {},
        utils
      );
      await handleAuthenticate();
      return failure.value?.text ?? null;
    }
  },
  [`${AUTHENTICATION_MANAGER}#handleAuthenticate#login`]: {
    run: async ({ authService, reread, utils }) => {
      const failure = slot(null);
      const handleAuthenticate = bindLifted(
        liftConstArrow(AUTHENTICATION_MANAGER, 'handleAuthenticate'),
        {
          authenticateInProgressRef: { current: false },
          accountMode: 'apiKeyPassword',
          apiKey: 'key',
          accountUsername: 'admin',
          password: 'Password-1',
          setAuthError: failure.set,
          setAuthLoading: () => undefined,
          authService,
          refreshAuth: reread,
          isAccountHolder,
          setShowAuthModal: () => undefined,
          clearCredentials: () => undefined,
          onSuccess: () => undefined,
          t: english
        },
        {},
        utils
      );
      await handleAuthenticate();
      return failure.value?.text ?? null;
    }
  },
  [`${SIGN_IN_PANE}#removeService#removeLoginService`]: {
    run: async ({ authService, reread, utils }) => {
      const failure = slot(null);
      const removeService = bindLifted(
        liftConstArrow(SIGN_IN_PANE, 'removeService'),
        {
          removing: { id: 'service-1', kind: 'oidc', displayName: 'Company sign-in' },
          removeKey: 'key',
          setRemoveBusy: () => undefined,
          setRemoving: () => undefined,
          setRemoveKey: () => undefined,
          setRemoveError: failure.set,
          authService,
          refreshAuth: reread
        },
        {},
        utils
      );
      await removeService();
      return failure.value?.text ?? null;
    }
  },
  [`${ACCESS_SETUP}#save#configureAccess`]: {
    run: async ({ authService, reread, readSetup, utils }) => {
      const { save, calls } = saveHarness(
        () => ({}),
        {
          authService,
          refreshAuth: reread,
          refreshSetupStatus: readSetup,
          getErrorMessage: utils('getErrorMessage'),
          getChangeErrorMessage: utils('getChangeErrorMessage'),
          t: english
        },
        utils
      );
      await save();
      return calls.errors.at(-1) ?? null;
    },
    setupRead: true
  },
  [`${ACCESS_SETUP}#save#setMainAdminPassword`]: {
    run: async ({ authService, reread, readSetup, utils }) => {
      const { save, calls } = saveHarness(
        () => ({}),
        {
          needsLocalPassword: true,
          validateAccountCredentials: () => ({ username: null, password: null, confirm: null }),
          setLocalErrors: () => undefined,
          setLocalCheckAttempt: () => undefined,
          localUsername: 'owner',
          localPassword: 'Password-1',
          localConfirm: 'Password-1',
          authService,
          refreshAuth: reread,
          refreshSetupStatus: readSetup,
          getErrorMessage: utils('getErrorMessage'),
          getChangeErrorMessage: utils('getChangeErrorMessage'),
          t: english
        },
        utils
      );
      await save();
      return calls.errors.at(-1) ?? null;
    },
    setupRead: true
  }
};

/** Runs one handler with its write answered by the deadline; returns what the page showed and sent. */
const runWithoutAnswer = async (site, write, status) => {
  const sent = [];
  globalThis.fetch = async (url) => {
    const address = String(url);
    sent.push(address);
    return address.endsWith('/api/auth/status') ? reply(200, status) : deadline();
  };
  try {
    const authService = await loadAuthService('en');
    const shown = await quietConsole(async () => {
      const answer = await CASES[site].run({
        authService,
        reread: () => authService.checkAuth(),
        readSetup: async () => {
          sent.push(SETUP_READ);
        },
        utils: await shippedUtils(site.split('#')[0])
      });
      // A read the handler starts without waiting for it still goes out within a few turns.
      await turns(5);
      return answer;
    });
    const written = sent.findIndex((address) => address.includes(WRITES[write]));
    return { shown, written, after: written < 0 ? [] : sent.slice(written + 1) };
  } finally {
    delete globalThis.fetch;
  }
};

const NOT_FINISHED_STATUS = {
  ...signedInAnswer('session-under-test', true),
  isAuthenticated: false,
  sessionType: null,
  sessionId: null,
  loginServices: [{ id: 'service-1' }]
};

test('a sign-in write with no answer says so and reads the sign-in state again, at every site that sends one', async () => {
  const sites = writeSites();
  assert.ok(sites.length > 0, 'no handler that sends an auth write was found');

  const failures = [];
  for (const site of sites) {
    const write = site.split('#')[2];
    if (!(site in CASES)) {
      failures.push(`${site}: no case here runs this ${write}`);
      continue;
    }
    const { shown, written, after } = await runWithoutAnswer(site, write, NOT_FINISHED_STATUS);
    if (written < 0) {
      failures.push(`${site}: the handler never sent the ${write}`);
      continue;
    }
    const expectedText =
      site.startsWith(`${ACCESS_SETUP}#`) || site.startsWith(`${SIGN_IN_PANE}#`)
        ? NO_ANSWER_TEXT
        : TIMEOUT_TEXT;
    if (shown !== expectedText && !(CASES[site].mayGoThrough && shown === null))
      failures.push(
        `${site}: a ${write} with no answer in 10 s shows "${shown}", not the expected sentence "${expectedText}"`
      );
    if (!after.some((address) => address.endsWith('/api/auth/status')))
      failures.push(
        `${site}: after the ${write} got no answer nothing read the sign-in state again, so the page keeps the state from before a write the server did not finish`
      );
    if (CASES[site].setupRead && !after.includes(SETUP_READ))
      failures.push(
        `${site}: after the ${write} got no answer the setup state was not read again, so the access settings keep the setup state from before the write`
      );
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});

test('a sign-in write with no answer that went through is not shown as failed', async () => {
  const finishedStatuses = {
    [`${AUTH_CONTEXT}#login#login`]: { ...signedInAnswer('new-session', true), loginServices: [] },
    [`${AUTH_CONTEXT}#startGuestSession#startGuestSession`]: {
      ...signedInAnswer('new-session', true),
      sessionType: 'guest',
      loginServices: []
    },
    [`${AUTHENTICATE_TAB}#handleAuthenticate#login`]: {
      ...signedInAnswer('new-session', true),
      loginServices: []
    },
    [`${AUTHENTICATION_MANAGER}#handleAuthenticate#login`]: {
      ...signedInAnswer('new-session', true),
      loginServices: []
    },
    [`${SIGN_IN_PANE}#removeService#removeLoginService`]: {
      ...signedInAnswer('new-session', true),
      loginServices: []
    },
    [`${ACCESS_SETUP}#save#configureAccess`]: {
      ...signedInAnswer('new-session', true),
      accountMode: 'unauthenticated',
      loginSetupPending: false,
      oidcPending: false,
      loginServices: []
    }
  };

  const failures = [];
  for (const site of writeSites()) {
    const write = site.split('#')[2];
    const isFirstPassword = site === `${ACCESS_SETUP}#save#setMainAdminPassword`;
    const status = isFirstPassword ? NOT_FINISHED_STATUS : finishedStatuses[site];
    const expected = isFirstPassword ? NO_ANSWER_TEXT : null;
    const { shown } = await runWithoutAnswer(site, write, status);
    if (shown !== expected) {
      failures.push(`${site}: expected "${expected}", got "${shown}"`);
    }
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});

/**
 * In the API-key sign-in modes the sign-in dialog warns that the API key may have been rotated, and
 * that warning is for a sign-in the server refused. A sign-in that never reached the server, or that
 * nothing answered, says nothing about the key.
 */
test('the API key rotation warning follows only a sign-in the server refused', async () => {
  const outcomes = [
    { name: 'the network dropped', answer: noAnswer, refused: false },
    { name: 'nothing answered in 10 s', answer: deadline, refused: false },
    {
      name: 'the server refused the credentials',
      answer: () =>
        reply(401, {
          error: 'Invalid API key, username or password',
          stageKey: 'errors.login.invalidCredentials'
        }),
      refused: true
    }
  ];

  const wrong = [];
  for (const outcome of outcomes) {
    globalThis.fetch = async (url) =>
      String(url).endsWith('/api/auth/status')
        ? reply(200, { isAuthenticated: false, sessionType: null })
        : outcome.answer();
    try {
      const authService = await loadAuthService('en');
      const dialog = signInDialog({
        accountMode: 'apiKeyPassword',
        apiKey: 'key',
        authLogin: (apiKey, username, password) => authService.login(apiKey, username, password),
        t: english
      });
      await quietConsole(() => dialog.run('handleAuthenticate')());
      if (dialog.refused.value !== outcome.refused)
        wrong.push(
          `${outcome.name}: the dialog ${dialog.refused.value ? 'shows' : 'does not show'} the warning that the API key may have been rotated`
        );
    } finally {
      delete globalThis.fetch;
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
