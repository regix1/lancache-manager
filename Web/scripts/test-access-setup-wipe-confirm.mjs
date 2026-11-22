import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftConstArrow } from './transpile-module.mjs';
import { failedAttempt, shownText } from './failure-attempt.mjs';

/**
 * Turning sign-in off deletes every account, so the server refuses the first save with a request
 * to confirm that names the count. These cases run the access settings' shipped Save against that
 * answer: the refusal opens the confirm instead of an error, Confirm sends the confirmation, and a
 * Confirm that fails keeps its message inside the dialog.
 */

/** The stage key the server answers an unconfirmed switch with. */
const CONFIRM_KEY = 'accessSetup.wipeConfirm.required';

/** Stands in for the client's API error: `save` reads only its `body`. */
class ApiError extends Error {
  constructor(body) {
    super(body.error);
    this.body = body;
  }
}

/**
 * Save on the access settings with sign-in being turned off, its request answered by `answer`.
 * `bindings` replaces any name the save reads, for a case that walks another path of it.
 */
const saveHarness = (answer, bindings = {}) => {
  const calls = { requests: [], errors: [], wipeErrors: [], wipeCounts: [], closed: 0 };
  const values = { mode: 'unauthenticated', apiKey: 'key' };
  const save = bindLifted(liftConstArrow('src/components/initialization/AccessSetup.tsx', 'save'), {
    busy: false,
    modeBlocked: false,
    apiKey: 'key',
    setError: (update) => calls.errors.push(shownText(update)),
    failedAttempt,
    setWipeError: (update) => calls.wipeErrors.push(shownText(update)),
    setWipeCount: (count) => calls.wipeCounts.push(count),
    ApiError,
    ACCOUNT_WIPE_CONFIRM_KEY: CONFIRM_KEY,
    t: (key) => key,
    needsLocalPassword: false,
    needsSignIn: false,
    setBusy: () => undefined,
    authService: {
      configureAccess: async (request) => {
        calls.requests.push(request);
        return answer(request);
      }
    },
    authenticationSetupRequired: false,
    signInModeFromEnvironment: false,
    oidc: false,
    credentialsNeeded: false,
    selectedConnected: undefined,
    allowedSubjects: '',
    mode: 'unauthenticated',
    acknowledged: true,
    setPassword: () => undefined,
    setClientSecret: () => undefined,
    setPrivateKey: () => undefined,
    setApiKey: () => undefined,
    refreshAuth: async () => undefined,
    refreshSetupStatus: async () => undefined,
    changeStep: () => undefined,
    startTest: async () => undefined,
    pendingLoginKind: null,
    onClose: () => {
      calls.closed += 1;
    },
    getErrorMessage: (error) => error.message,
    formValues: values,
    formValuesRef: { current: values },
    ...bindings
  });
  return { save, calls };
};

test('an unconfirmed switch opens the confirm with the count the server gives, and no error', async () => {
  const { save, calls } = saveHarness(() => {
    throw new ApiError({
      stageKey: CONFIRM_KEY,
      error: 'Turning sign-in off deletes all 3 accounts. Confirm to continue',
      context: { count: 3 }
    });
  });

  await save();

  assert.equal(calls.requests[0].confirmedAccountCount, undefined);
  assert.deepEqual(calls.wipeCounts, [3]);
  assert.deepEqual(calls.errors, [null], 'the confirm request was shown as an error');
  assert.equal(calls.closed, 0);
});

test('Confirm sends the confirmation with the count it showed, then closes the confirm and the settings', async () => {
  const { save, calls } = saveHarness(() => ({
    requiresLoginTest: false,
    requiresOidcTest: false
  }));

  await save(3);

  assert.equal(calls.requests[0].confirmedAccountCount, 3);
  assert.equal(
    'confirmAccountWipe' in calls.requests[0],
    false,
    'the request still sends the old flag'
  );
  assert.deepEqual(calls.wipeCounts, [null]);
  assert.equal(calls.closed, 1);
});

test('a Confirm answered with a new count keeps the confirm open with that count', async () => {
  const { save, calls } = saveHarness(() => {
    throw new ApiError({
      stageKey: CONFIRM_KEY,
      error: 'Turning sign-in off deletes all 4 accounts. Confirm to continue',
      context: { count: 4 }
    });
  });

  await save(3);

  assert.equal(calls.requests[0].confirmedAccountCount, 3);
  assert.deepEqual(calls.wipeCounts, [4]);
  assert.equal(calls.closed, 0);
});

test('a Confirm that fails shows its message inside the confirm', async () => {
  const { save, calls } = saveHarness(() => {
    throw new Error('The database is unavailable');
  });

  await save(3);

  assert.deepEqual(calls.wipeErrors, ['The database is unavailable']);
  assert.deepEqual(calls.errors, [], 'the failure was shown behind the confirm');
  assert.deepEqual(calls.wipeCounts, [], 'the confirm closed on a failure');
});

// Every other failure of the access settings shows its text on the page.

test('a save that fails before any confirm shows its message on the page', async () => {
  const { save, calls } = saveHarness(() => {
    throw new Error('The database is unavailable');
  });

  await save();

  assert.deepEqual(calls.errors, ['The database is unavailable']);
  assert.deepEqual(calls.wipeErrors, []);
  assert.equal(calls.closed, 0);
});

test('a save with no API key shows that the key is needed and sends nothing', async () => {
  const { save, calls } = saveHarness(() => ({}), { apiKey: '  ' });

  await save();

  assert.deepEqual(calls.errors, ['accessSetup.keyRequired']);
  assert.deepEqual(calls.requests, []);
});

test('a refused owner sign-in shows the reason the server gave', async () => {
  const { save, calls } = saveHarness(() => ({}), {
    needsSignIn: true,
    ownerSso: false,
    username: 'owner',
    password: 'wrong',
    login: async () => ({ success: false, message: 'Wrong username or password' })
  });

  await save();

  assert.deepEqual(calls.errors, ['Wrong username or password']);
  assert.deepEqual(calls.requests, []);
});

test('an owner password saved while the form changed says the form changed', async () => {
  const values = { mode: 'password', apiKey: 'key', localPassword: 'secret' };
  const formValuesRef = { current: values };
  const { save, calls } = saveHarness(() => ({}), {
    needsLocalPassword: true,
    validateAccountCredentials: () => ({ username: null, password: null, confirm: null }),
    setLocalErrors: () => undefined,
    setLocalCheckAttempt: () => undefined,
    localUsername: 'owner',
    localPassword: 'secret',
    localConfirm: 'secret',
    authService: {
      setMainAdminPassword: async () => {
        formValuesRef.current = { ...values, localPassword: 'secret2' };
      }
    },
    formValues: values,
    formValuesRef
  });

  await save();

  assert.deepEqual(calls.errors, ['accessSetup.changedWhileSaving']);
  assert.equal(calls.closed, 0);
});

test('a callback address that cannot be copied says so', async () => {
  const errors = [];
  const copyCallback = bindLifted(
    liftConstArrow('src/components/initialization/AccessSetup.tsx', 'copyCallback'),
    {
      copyText: async () => false,
      setCopied: () => undefined,
      scheduleCopiedReset: () => undefined,
      setError: (update) => errors.push(shownText(update)),
      failedAttempt,
      t: (key) => key
    }
  );

  await copyCallback('callback', 'https://lancache.test/callback');

  assert.deepEqual(errors, ['accessSetup.copyFailed']);
});

test('a sign-in test that cannot start shows why', async () => {
  const errors = [];
  const testSignIn = bindLifted(
    liftConstArrow('src/components/initialization/AccessSetup.tsx', 'testSignIn'),
    {
      busy: false,
      testBlocked: false,
      needsSignIn: false,
      setResumeTest: () => undefined,
      changeStep: () => undefined,
      setBusy: () => undefined,
      startTest: async () => {
        throw new Error('The identity service did not answer');
      },
      pendingLoginKind: 'google',
      setError: (update) => errors.push(shownText(update)),
      failedAttempt,
      getErrorMessage: (error) => error.message
    }
  );

  await testSignIn();

  assert.deepEqual(errors, ['The identity service did not answer']);
});
