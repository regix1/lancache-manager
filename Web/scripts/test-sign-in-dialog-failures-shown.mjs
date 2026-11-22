import assert from 'node:assert/strict';
import test from 'node:test';
import { failedAttempt, slot } from './failure-attempt.mjs';
import { bindLifted, compileTree, liftConstArrow } from './transpile-module.mjs';

/**
 * Every failure of the sign-in dialog and of the account delete dialog shows its text inside the
 * open dialog. Each case runs a shipped handler against an answer that fails and reads the failure
 * the dialog then holds.
 */

const SIGN_IN = 'src/components/modals/auth/AuthenticationModal.tsx';
const ACCOUNTS = 'src/components/features/user/AccountDialogs.tsx';

const { requiresApiKey, usesOidc } = await import(await compileTree('../src/utils/accountMode.ts'));

/** The sign-in dialog's state and the names its handlers read, with `overrides` replacing any. */
const signInDialog = (overrides = {}) => {
  const shown = slot(null);
  const refused = slot(false);
  const bindings = {
    resetStatus: { isResetting: false },
    authenticateInProgressRef: { current: false },
    requiresApiKey,
    usesOidc,
    accountMode: 'password',
    apiKey: '',
    username: 'owner',
    password: 'secret',
    setAuthError: shown.set,
    setSignInRefused: refused.set,
    setAuthenticating: () => undefined,
    startingService: null,
    setStartingService: () => undefined,
    guestModeLocked: false,
    setCheckingDataAvailability: () => undefined,
    setDataAvailable: () => undefined,
    onAuthComplete: () => assert.fail('a failed attempt completed the sign-in'),
    authService: {
      checkAuth: async () => ({ hasData: true }),
      startLogin: async () => {
        throw new Error('The identity service did not answer');
      }
    },
    authLogin: async () => ({ success: false, message: 'Wrong username or password' }),
    authStartGuest: async () => ({ success: false, message: 'Guest sessions are full' }),
    failedAttempt,
    getErrorMessage: (error) => error.message,
    t: (key) => key,
    ...overrides
  };
  const run = (name) => bindLifted(liftConstArrow(SIGN_IN, name), bindings);
  bindings.checkDataAvailability = run('checkDataAvailability');
  return { run, shown: () => shown.value?.text, refused };
};

test('a sign-in with no API key says the key is needed', async () => {
  const dialog = signInDialog({ accountMode: 'apiKeyPassword' });
  await dialog.run('handleAuthenticate')();
  assert.equal(dialog.shown(), 'modals.auth.errors.apiKeyRequired');
});

test('a refused sign-in shows the reason the server gave', async () => {
  const dialog = signInDialog();
  await dialog.run('handleAuthenticate')();
  assert.equal(dialog.shown(), 'Wrong username or password');
  assert.equal(dialog.refused.value, true);
});

test('a sign-in that fails to reach the server shows why', async () => {
  const dialog = signInDialog({
    authLogin: async () => {
      throw new Error('The server did not answer');
    }
  });
  await dialog.run('handleAuthenticate')();
  assert.equal(dialog.shown(), 'The server did not answer');
  assert.equal(dialog.refused.value, false);
});

test('a sign-in service started with no API key says the key is needed', async () => {
  const dialog = signInDialog({ accountMode: 'apiKeyOidc' });
  await dialog.run('startService')({ id: 'google' });
  assert.equal(dialog.shown(), 'modals.auth.errors.apiKeyRequired');
});

test('a sign-in service that cannot start shows why', async () => {
  const dialog = signInDialog();
  await dialog.run('startService')({ id: 'google' });
  assert.equal(dialog.shown(), 'The identity service did not answer');
});

test('guest access while guests are locked out says so', async () => {
  const dialog = signInDialog({ guestModeLocked: true });
  await dialog.run('handleStartGuestMode')();
  assert.equal(dialog.shown(), 'modals.auth.errors.guestModeDisabled');
});

test('guest access with no downloads recorded says there is nothing to show', async () => {
  const dialog = signInDialog({
    authService: { checkAuth: async () => ({ hasData: false, hasDataLoaded: false }) }
  });
  await dialog.run('handleStartGuestMode')();
  assert.equal(dialog.shown(), 'modals.auth.errors.guestModeNoData');
});

test('a refused guest session shows the reason the server gave', async () => {
  const dialog = signInDialog();
  await dialog.run('handleStartGuestMode')();
  assert.equal(dialog.shown(), 'Guest sessions are full');
});

test('a guest session that fails to start says guest access is unavailable', async () => {
  const dialog = signInDialog({
    authStartGuest: async () => {
      throw new Error('The server did not answer');
    }
  });
  await dialog.run('handleStartGuestMode')();
  assert.equal(dialog.shown(), 'modals.auth.errors.guestModeUnavailable');
});

test('a failed account delete shows the reason inside the delete dialog', async () => {
  const shown = slot(null);
  const runConfirmation = bindLifted(liftConstArrow(ACCOUNTS, 'runConfirmation'), {
    deleteInProgressRef: { current: false },
    setBusyAccountId: () => undefined,
    deleteAccount: async () => {
      throw new Error('The last administrator cannot be deleted');
    },
    onConfirmationClose: () => assert.fail('a failed delete closed its dialog'),
    setDeleteError: shown.set,
    failedAttempt,
    getErrorMessage: (error) => error.message,
    notifyError: () => undefined,
    t: (key) => key
  });

  await runConfirmation({ account: { id: 'b' } });

  assert.equal(shown.value?.text, 'The last administrator cannot be deleted');
});
