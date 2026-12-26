import assert from 'node:assert/strict';
import test from 'node:test';
import {
  bindLifted,
  compileToUrl,
  liftHookCallback,
  loadApi,
  MemoryStorage,
  moduleUrl
} from './transpile-module.mjs';
import { turns } from './component-hooks.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { challenge, CODE_STEPS, openTabOn, sendCode } from './login-hook-drivers.mjs';

const storeUrls = new Map();

const loadStore = async (nonce, context) => {
  const originals = new Map(
    ['window', 'sessionStorage', 'localStorage'].map((name) => [
      name,
      Object.getOwnPropertyDescriptor(globalThis, name)
    ])
  );
  const page = new EventTarget();
  const subscriptions = [];
  let store;
  context.after(() => {
    for (const [name, handler] of subscriptions) page.removeEventListener(name, handler);
    for (const service of ['Steam', 'Epic', 'Xbox']) store?.resetPersistentLoginState(service);
    storeUrls.delete(nonce);
    for (const [name, descriptor] of originals) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else delete globalThis[name];
    }
  });
  const globals = {
    window: {
      addEventListener(name, handler) {
        subscriptions.push([name, handler]);
        page.addEventListener(name, handler);
      }
    },
    sessionStorage: new MemoryStorage(),
    localStorage: new MemoryStorage()
  };
  for (const [name, value] of Object.entries(globals))
    Object.defineProperty(globalThis, name, { configurable: true, writable: true, value });
  const reactUrl = moduleUrl(
    `// ${nonce}\nexport const useSyncExternalStore = (_subscribe, snapshot) => snapshot();`
  );
  const apiUrl = moduleUrl(`// ${nonce}\nexport default {};`);
  const guardsUrl = await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/typeGuards.ts'
  );
  const authStageUrl = await compileToUrl('../src/hooks/authStage.ts');
  const timeoutUrl = await compileToUrl('../src/hooks/loginAttemptTimeout.ts');
  const constantsUrl = await compileToUrl(
    '../src/components/features/prefill/persistentPrefillConstants.ts'
  );
  const storeUrl = `${await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/persistentLoginStore.ts',
    {
      react: reactUrl,
      '@services/api.service': apiUrl,
      '@components/features/prefill/persistentPrefillConstants': constantsUrl,
      '@utils/storage': `${await compileToUrl('../src/utils/storage.ts')}#${nonce}`,
      '@hooks/authStage': authStageUrl,
      '@hooks/loginAttemptTimeout': timeoutUrl,
      '@hooks/useEndedAttemptAccess': await compileToUrl('../src/hooks/useEndedAttemptAccess.ts', {
        react: moduleUrl(
          'export const useCallback = undefined, useLayoutEffect = undefined, useRef = undefined, useState = undefined;'
        )
      }),
      './typeGuards': guardsUrl
    }
  )}#${nonce}`;
  storeUrls.set(nonce, storeUrl);
  store = await import(storeUrl);
  return store;
};

const loadHost = async (storeUrl, nonce) => {
  const reactUrl = moduleUrl(
    `// ${nonce}\nexport const useCallback = (callback) => callback; export const useEffect = (callback) => callback(); export const useRef = (value) => ({ current: value }); export const useState = (value) => [value, () => undefined];`
  );
  const i18nUrl = moduleUrl(
    `// ${nonce}\nexport const useTranslation = () => ({ t: (key) => key });`
  );
  const hostUrl = await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/login/usePersistentLoginHost.ts',
    {
      react: reactUrl,
      'react-i18next': i18nUrl,
      '../persistentLoginStore': storeUrl
    }
  );
  return await import(hostUrl);
};

test('a pending reuse hides manual prompting, then rejection permits a manual retry', async (context) => {
  const store = await loadStore('pending-rejection', context);
  const host = await loadHost(storeUrls.get('pending-rejection'), 'pending-host');

  for (const service of ['Steam', 'Epic', 'Xbox']) {
    store.setPersistentLoginStartSessionId(service, 'reuse-session', true);
    assert.equal(
      store.armPersistentLoginTimeout(service, Date.now() + 60_000, {
        noResult: 'no result',
        timedOut: 'timed out'
      }),
      true
    );
    store.updatePersistentLoginState(service, (current) => ({ ...current, loading: true }));

    assert.equal(store.isPersistentLoginIntegrationReuse(service), true);
    assert.equal(store.hasActivePersistentLogin(service), true);
    assert.equal(
      host.usePersistentLoginHost({
        service,
        state: {
          authenticated: false,
          dismissed: false,
          hasChallenge: false,
          loading: true,
          error: null
        },
        startLogin: () => undefined,
        resumeModal: () => undefined,
        open: true,
        isRunning: true,
        isAuthenticated: false
      }).opened,
      false,
      `${service} reuse waits on the card instead of opening the shared credential form`
    );
  }

  store.clearPersistentLoginIntegrationReuse('Steam');
  store.updatePersistentLoginState('Steam', (current) => ({
    ...current,
    loading: false,
    error: { text: 'integration login rejected' }
  }));

  assert.equal(store.isPersistentLoginIntegrationReuse('Steam'), false);
  assert.equal(store.hasActivePersistentLogin('Steam'), false);

  store.setPersistentLoginStartSessionId('Steam', 'manual-session', false);
  const manualRequest = store.consumePersistentLoginStartRequest('Steam');
  assert.deepEqual(manualRequest, {
    sessionId: 'manual-session',
    reuseIntegration: false
  });
});

test('a refusal an update confirms is written once and goes when nobody listens for its end', async (context) => {
  const store = await loadStore('confirmed-refusal', context);
  const refusal = { text: 'another sign-in runs', key: 'errors.prefill.loginInProgress' };
  store.updatePersistentLoginState('Steam', (current) => ({ ...current, error: refusal }));
  const refused = store.getPersistentLoginState('Steam');

  store.notePersistentLoginSession('Steam', { authState: 'LoggingIn', loginAttempt: 8 });
  store.notePersistentLoginSession('Steam', { authState: 'PasswordRequired', loginAttempt: 8 });
  assert.equal(
    store.getPersistentLoginState('Steam'),
    refused,
    'a new entry would add the failure to the activity log again'
  );

  store.notePersistentLoginSession('Steam', null);
  assert.equal(store.getPersistentLoginState('Steam').error, null);
});

test('a reset invalidates stale reuse before a new manual attempt owns the service', async (context) => {
  const store = await loadStore('stale-completion', context);

  store.setPersistentLoginStartSessionId('Epic', 'reuse-session', true);
  store.updatePersistentLoginState('Epic', (current) => ({ ...current, loading: true }));
  const reuseEpoch = store.getPersistentLoginEpoch('Epic');

  store.resetPersistentLoginState('Epic');
  store.setPersistentLoginStartSessionId('Epic', 'manual-session', false);

  assert.ok(store.getPersistentLoginEpoch('Epic') > reuseEpoch);
  assert.equal(store.isPersistentLoginIntegrationReuse('Epic'), false);
  assert.deepEqual(store.consumePersistentLoginStartRequest('Epic'), {
    sessionId: 'manual-session',
    reuseIntegration: false
  });
});

test('an explicit same-session request resumes pending state without a duplicate start', async (context) => {
  const store = await loadStore('same-session-resume', context);
  const host = await loadHost(storeUrls.get('same-session-resume'), 'same-session-host');
  const deadline = Date.now() + 60_000;
  store.setPersistentLoginStartSessionId('Epic', 'epic-session');
  assert.equal(
    store.armPersistentLoginTimeout('Epic', deadline, {
      noResult: 'no result',
      timedOut: 'timed out'
    }),
    true
  );
  store.updatePersistentLoginState('Epic', (current) => ({
    ...current,
    sessionId: 'epic-session',
    pendingChallenge: {
      type: 'challenge',
      challengeId: 'epic-challenge',
      credentialType: 'password',
      serverPublicKey: 'key',
      createdAt: new Date().toISOString(),
      expiresAt: new Date(deadline).toISOString(),
      operationId: 'epic-operation'
    },
    dismissed: true
  }));
  store.requestPersistentLoginAttempt('Epic');
  const nonce = store.usePersistentLoginRequestNonce('Epic');
  let starts = 0;
  let resumes = 0;
  const options = {
    service: 'Epic',
    state: {
      authenticated: false,
      dismissed: false,
      hasChallenge: true,
      loading: false,
      error: null
    },
    startLogin: () => {
      starts += 1;
    },
    resumeModal: () => {
      resumes += 1;
    },
    open: true,
    isRunning: true,
    isAuthenticated: false,
    onAuthenticated: () => undefined,
    autoStart: true
  };

  assert.equal(host.usePersistentLoginHost(options).opened, true);
  assert.equal(host.usePersistentLoginHost(options).opened, true);
  assert.equal(store.usePersistentLoginRequestNonce('Epic'), nonce);
  assert.equal(store.getPersistentLoginState('Epic').loginDeadline, deadline);
  assert.equal(store.getPersistentLoginState('Epic').dismissed, false);
  assert.equal(starts, 0);
  assert.equal(resumes, 1);
});

test('an account change clears a pending saved-login reuse without changing shared containers', async (context) => {
  const store = await loadStore('identity-transition', context);
  const sharedContainers = new Map([
    ['Steam', { isRunning: true, isAuthenticated: false, sessionId: 'shared-session' }]
  ]);
  let persistentLoginTarget = 'steam';
  store.setPersistentLoginStartSessionId('Steam', 'shared-session', true);
  store.updatePersistentLoginState('Steam', (current) => ({ ...current, loading: true }));

  const onIdentityChange = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useEffect',
      'privateReuseServiceKeys'
    ),
    {
      privateAvailabilityIdentityAppliedRef: { current: 'authenticated:account-a:session-a' },
      privateAvailabilityIdentity: 'authenticated:account-b:session-b',
      login: {
        current: new Map([
          [
            'steam',
            {
              serviceKey: 'steam',
              sessionId: 'shared-session',
              identity: 'authenticated:account-a:session-a',
              visible: true
            }
          ]
        ])
      },
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
      isPersistentLoginIntegrationReuse: store.isPersistentLoginIntegrationReuse,
      isScheduledPrefillAccountService: (serviceKey) =>
        serviceKey === 'steam' || serviceKey === 'epic' || serviceKey === 'xbox',
      getPersistentServiceId: (serviceKey) =>
        ({ steam: 'Steam', epic: 'Epic', xbox: 'Xbox' })[serviceKey],
      getPersistentLoginState: store.getPersistentLoginState,
      getPersistentLoginStartRequest: store.getPersistentLoginStartRequest,
      resetPersistentLoginState: store.resetPersistentLoginState,
      setPersistentLoginTarget: (update) => {
        persistentLoginTarget = update(persistentLoginTarget);
      }
    }
  );

  onIdentityChange();

  assert.equal(store.isPersistentLoginIntegrationReuse('Steam'), false);
  assert.equal(store.hasActivePersistentLogin('Steam'), false);
  assert.equal(persistentLoginTarget, null);
  assert.deepEqual(sharedContainers.get('Steam'), {
    isRunning: true,
    isAuthenticated: false,
    sessionId: 'shared-session'
  });
});

test('an availability response from a prior account cannot populate the new account cache', async () => {
  let resolveAvailability;
  const availability = new Promise((resolve) => {
    resolveAvailability = resolve;
  });
  const availabilityIdentityRef = { current: 'authenticated:account-a:session-a' };
  const availabilityWrites = [];
  const availabilityIdentityWrites = [];
  const loadingWrites = [];
  const loadAvailability = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useCallback',
      'getPersistentIntegrationLoginAvailability'
    ),
    {
      privateAvailabilityIdentityRef: availabilityIdentityRef,
      integrationLoginRequestRef: { current: null },
      integrationLoginAvailabilityIdentityRef: { current: '' },
      integrationLoginErrorsIdentityRef: { current: '' },
      canUseSavedLogin: true,
      requiresIndividualAccount: false,
      noteSavedLogin: (_service, value) => availabilityWrites.push(value),
      setIntegrationLoginAvailabilityByService: (value) => availabilityWrites.push(value),
      setIntegrationLoginAvailabilityIdentity: (value) => availabilityIdentityWrites.push(value),
      setIntegrationLoginErrors: (value) => availabilityWrites.push(value),
      setIntegrationLoginErrorsIdentity: (value) => availabilityIdentityWrites.push(value),
      setLoadingIntegrationLoginAvailability: (value) => loadingWrites.push(value),
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam'],
      ApiService: {
        getPersistentIntegrationLoginAvailability: () => availability
      },
      getPersistentServiceId: () => 'Steam',
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    }
  );

  const request = loadAvailability();
  availabilityIdentityRef.current = 'authenticated:account-b:session-b';
  resolveAvailability({ available: true, account: 'account-a', reason: null });
  await request;

  assert.deepEqual(availabilityWrites, []);
  assert.deepEqual(availabilityIdentityWrites, []);
  assert.deepEqual(loadingWrites, [true]);
});

test('an authenticated shared caller without an individual account gets account-required availability', async () => {
  const availabilityWrites = [];
  const availabilityIdentityWrites = [];
  const loadingWrites = [];
  let availabilityCalls = 0;
  const loadAvailability = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useCallback',
      'getPersistentIntegrationLoginAvailability'
    ),
    {
      privateAvailabilityIdentityRef: { current: 'authenticated::shared-session' },
      integrationLoginRequestRef: { current: null },
      integrationLoginAvailabilityIdentityRef: { current: '' },
      integrationLoginErrorsIdentityRef: { current: '' },
      canUseSavedLogin: false,
      requiresIndividualAccount: true,
      setIntegrationLoginAvailabilityByService: (value) => availabilityWrites.push(value),
      setIntegrationLoginAvailabilityIdentity: (value) => availabilityIdentityWrites.push(value),
      setIntegrationLoginErrors: () => undefined,
      setIntegrationLoginErrorsIdentity: () => undefined,
      setLoadingIntegrationLoginAvailability: (value) => loadingWrites.push(value),
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
      ApiService: {
        getPersistentIntegrationLoginAvailability: () => {
          availabilityCalls += 1;
          return Promise.resolve({ available: true, account: 'must-not-read', reason: null });
        }
      },
      getPersistentServiceId: (serviceKey) => serviceKey,
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    }
  );

  await loadAvailability();

  assert.equal(availabilityCalls, 0);
  assert.equal(availabilityIdentityWrites[0], 'authenticated::shared-session');
  assert.deepEqual(loadingWrites, [false]);
  assert.deepEqual(
    [...availabilityWrites[0]],
    [
      ['steam', { available: false, account: null, reason: 'account-required' }],
      ['epic', { available: false, account: null, reason: 'account-required' }],
      ['xbox', { available: false, account: null, reason: 'account-required' }]
    ]
  );
});

function availabilitySession() {
  const pending = [];
  const state = { values: new Map(), errors: {}, loading: false, identity: null };
  const bindings = {
    privateAvailabilityIdentityRef: { current: 'authenticated:a:session-a' },
    integrationLoginRequestRef: { current: null },
    integrationLoginAvailabilityIdentityRef: { current: '' },
    integrationLoginErrorsIdentityRef: { current: '' },
    failedAttempt,
    canUseSavedLogin: true,
    requiresIndividualAccount: false,
    noteSavedLogin: () => undefined,
    setIntegrationLoginAvailabilityByService: (values) => {
      state.values = typeof values === 'function' ? values(state.values) : values;
    },
    setIntegrationLoginAvailabilityIdentity: (identity) => {
      state.identity = identity;
      bindings.integrationLoginAvailabilityIdentityRef.current = identity;
    },
    setIntegrationLoginErrors: (errors) => {
      state.errors = typeof errors === 'function' ? errors(state.errors) : errors;
    },
    setIntegrationLoginErrorsIdentity: (identity) => {
      bindings.integrationLoginErrorsIdentityRef.current = identity;
    },
    setLoadingIntegrationLoginAvailability: (loading) => {
      state.loading = loading;
    },
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic'],
    ApiService: {
      getPersistentIntegrationLoginAvailability: (service, signal) =>
        new Promise((resolve, reject) => {
          pending.push({ service, signal, resolve, reject });
        })
    },
    getPersistentServiceId: (service) => service,
    isAbortError: (error) => error.name === 'AbortError',
    getErrorMessage: (error) => error.message
  };
  const source = liftHookCallback(
    'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
    'useCallback',
    'getPersistentIntegrationLoginAvailability'
  );
  return {
    pending,
    state,
    bindings,
    load: (signal) => bindLifted(source, bindings)(signal),
    finish: (offset, available) => {
      for (const request of pending.slice(offset, offset + 2)) {
        request.resolve({
          available,
          account: available ? 'saved-account' : null,
          reason: available ? null : 'no-saved-login'
        });
      }
    }
  };
}

test('a newer same-owner availability result survives an older response that ignores abort', async () => {
  const f = availabilitySession();
  const old = f.load();
  const current = f.load();
  assert.equal(f.pending[0].signal.aborted, true);
  f.finish(2, true);
  await current;
  const accepted = f.state.values;
  f.finish(0, false);
  await old;
  assert.equal(f.state.values, accepted);
  assert.equal(f.state.values.get('steam').available, true);
  assert.equal(f.state.loading, false);
});

test('fresh and refreshed availability follows authoritative truth in both directions', async () => {
  const f = availabilitySession();
  for (const [index, available] of [true, false, true].entries()) {
    const previous = f.state.values;
    const request = f.load();
    assert.equal(f.state.values, previous, 'checking retains same-owner content');
    assert.equal(f.state.loading, index === 0);
    f.finish(index * 2, available);
    await request;
    assert.equal(f.state.values.get('steam').available, available);
    assert.equal(f.state.loading, false);
  }
});

test('mounted owner replacement and reconnect supersede pending availability without old finally clearing checking', async () => {
  const f = availabilitySession();
  const opening = new AbortController();
  const old = f.load(opening.signal);
  opening.abort();
  const reopened = f.load(new AbortController().signal);
  f.finish(0, false);
  await old;
  assert.equal(f.state.loading, true);
  assert.equal(f.state.values.size, 0);
  const reconnected = f.load();
  f.pending[2].reject(new DOMException('canceled', 'AbortError'));
  f.pending[3].resolve({ available: false });
  await reopened;
  assert.equal(f.state.loading, true);
  f.finish(4, true);
  await reconnected;
  assert.equal(f.state.values.get('steam').available, true);
  assert.equal(f.state.loading, false);
});

test('account changes and ownerless transitions reject all late private writes', async () => {
  const f = availabilitySession();
  const old = f.load();
  f.bindings.privateAvailabilityIdentityRef.current = 'authenticated:b:session-b';
  const current = f.load();
  f.finish(2, false);
  await current;
  f.finish(0, true);
  await old;
  assert.equal(f.state.identity, 'authenticated:b:session-b');
  assert.equal(f.state.values.get('steam').available, false);
  const pending = f.load();
  f.bindings.privateAvailabilityIdentityRef.current = 'authenticated::shared';
  f.bindings.canUseSavedLogin = false;
  f.bindings.requiresIndividualAccount = true;
  await f.load();
  assert.equal(f.pending.length, 6, 'ownerless transition sends no request');
  assert.equal(f.pending[4].signal.aborted, true);
  f.finish(4, true);
  await pending;
  assert.equal(f.state.values.get('steam').reason, 'account-required');
  assert.equal(f.state.loading, false);
});

test('one service failure preserves Steam success and a retry restores the missing availability', async () => {
  const f = availabilitySession();
  const request = f.load();
  f.pending[0].resolve({ available: true, account: 'saved-account', reason: null });
  f.pending[1].reject(new Error('unreachable'));
  await request;
  assert.equal(f.state.values.get('steam').available, true);
  assert.equal(f.state.values.has('epic'), false);
  assert.equal(f.state.errors.epic?.text, 'unreachable');
  const retry = f.load();
  f.finish(2, true);
  await retry;
  assert.equal(f.state.values.get('epic').available, true);
  assert.equal(f.state.values.get('epic').reason, null);
  assert.equal(f.state.errors.epic, undefined);
});

test('an aborted caller cannot issue requests or disturb a newer availability request', async () => {
  const f = availabilitySession();
  const current = f.load();
  const closed = new AbortController();
  closed.abort();
  await f.load(closed.signal);
  assert.equal(f.pending.length, 2);
  assert.equal(f.pending[0].signal.aborted, false);
  assert.equal(f.state.loading, true);
  f.finish(0, true);
  await current;
});

test('the shared API sends availability, reuse mode, and qualified login and logout identity', async () => {
  const api = await loadApi('transport');
  const requests = [];
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (input, init) => {
    requests.push({ input: String(input), init });
    return new Response(
      JSON.stringify(
        init?.method === 'POST'
          ? { authenticated: true, sessionId: 'session-1' }
          : { available: true, account: 'masked-account', reason: null }
      ),
      {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      }
    );
  };

  try {
    const availability = await api.getPersistentIntegrationLoginAvailability('Xbox');
    const loginId = '9df9a98a-7d81-42b5-bec8-b031323450e2';
    const login = await api.startPersistentLogin('Xbox', 'session-1', true, loginId);
    await api.cancelPersistentLogin('Xbox', 'session-1', { loginId });
    await api.logoutPersistentPrefillContainer('Xbox', 'session-1');

    assert.deepEqual(availability, { available: true, account: 'masked-account', reason: null });
    assert.deepEqual(login, { authenticated: true, sessionId: 'session-1' });
    assert.match(requests[0].input, /integration-login\?service=Xbox$/);
    assert.equal(requests[0].init.body, undefined);
    assert.deepEqual(JSON.parse(requests[1].init.body), {
      service: 'Xbox',
      sessionId: 'session-1',
      reuseIntegration: true,
      loginId
    });
    assert.deepEqual(JSON.parse(requests[2].init.body), {
      service: 'Xbox',
      sessionId: 'session-1',
      loginId
    });
    assert.deepEqual(JSON.parse(requests[3].init.body), {
      service: 'Xbox',
      sessionId: 'session-1'
    });
    assert.equal('accountId' in JSON.parse(requests[1].init.body), false);
    assert.equal('ownerId' in JSON.parse(requests[1].init.body), false);
  } finally {
    globalThis.fetch = originalFetch;
  }
});

for (const reason of ['unknown', null])
  test(`the availability API rejects unavailable reason ${reason}`, async (context) => {
    const api = await loadApi(`invalid-${reason}`);
    const originalFetch = globalThis.fetch;
    context.after(() => {
      globalThis.fetch = originalFetch;
    });
    globalThis.fetch = async () =>
      new Response(JSON.stringify({ available: false, account: null, reason }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      });
    await assert.rejects(
      api.getPersistentIntegrationLoginAvailability('Steam'),
      (error) =>
        error.name === 'ApiError' &&
        error.kind === 'parse' &&
        error.message === 'errors.integration.statusUnavailable'
    );
  });

const REFUSED = {
  '2fa': 'modals.steamAuth.errors.codeRejected',
  steamguard: 'modals.steamAuth.errors.emailCodeRejected',
  'authorization-url': 'modals.epicAuth.errors.codeRejected'
};

/**
 * A container's sign-in at the code step `type`, left by a reload after `before` ran. `ask` hands the
 * reloaded page a question: read from the server, or pushed once the saved clock is back in place.
 */
const reloadedCodeStep = async (t, type, before) => {
  const [service] = CODE_STEPS[type];
  const storage = new MemoryStorage();
  const left = await openTabOn(t, storage, service);
  left.reply = { ...challenge('code-1', type), sessionId: 'session' };
  await left.start();
  await before(left);
  await turns(2);
  left.hide();
  left.depart();
  const key = `persistent-login-deadline:${service}`;
  const saved = JSON.parse(storage.getItem(key));
  const reload = async () => {
    const flow = await openTabOn(t, storage, service);
    return {
      flow,
      ask: async (way, id, credentialType = type) => {
        const question = { ...challenge(id, credentialType), sessionId: 'session' };
        const texts = flow.store.persistentLoginMessages((text) => text, service);
        if (way === 'read') {
          flow.poll = async () => question;
          await flow.store.reconcilePersistentLoginFromServer(service, 'session', texts);
        } else {
          flow.store.restorePersistentLoginClock(service, 'session', texts);
          flow.handlers.get(`challenge:${service}`)({ sessionId: 'session', challenge: question });
        }
        const { state } = flow.render();
        assert.equal(
          flow.store.getPersistentLoginState(service).pendingChallenge.challengeId,
          id,
          'the question is not on screen'
        );
        assert.equal(state.loading, false, 'the box of the question is locked');
        return state.error;
      }
    };
  };
  return { storage, key, saved, reload };
};

for (const type of Object.keys(CODE_STEPS))
  for (const way of ['read', 'push']) {
    test(`a refused ${type} code says so after a reload, by ${way}`, async (t) => {
      const { reload } = await reloadedCodeStep(t, type, (flow) => void sendCode(flow, type));
      const { ask } = await reload();
      assert.equal(await ask(way, 'code-2'), REFUSED[type]);
    });

    test(`the same ${type} question again after a reload is no refusal, by ${way}`, async (t) => {
      const { reload } = await reloadedCodeStep(t, type, (flow) => void sendCode(flow, type));
      const { ask } = await reload();
      assert.equal(await ask(way, 'code-1'), null);
    });

    test(`a ${type} question after a reload without a sent code is no refusal, by ${way}`, async (t) => {
      const { reload } = await reloadedCodeStep(t, type, () => undefined);
      const { ask } = await reload();
      assert.equal(await ask(way, 'code-2'), null);
    });
  }

test('the same question again after a reload keeps the sent code, so the next one reads as refused', async (t) => {
  const { reload } = await reloadedCodeStep(t, '2fa', (flow) => void sendCode(flow, '2fa'));
  const { ask } = await reload();
  assert.equal(await ask('read', 'code-1'), null);
  assert.equal(await ask('push', 'code-2'), REFUSED['2fa']);
});

test('a refusal shown before the reload is not shown again for a later question', async (t) => {
  const { reload } = await reloadedCodeStep(t, '2fa', async (flow) => {
    void sendCode(flow, '2fa');
    await turns(2);
    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: challenge('code-2', '2fa')
    });
    assert.equal(
      flow.store.getPersistentLoginState('Steam').refusedCodeError,
      REFUSED['2fa'],
      'the page did not show the refusal before the reload'
    );
  });
  const { ask } = await reload();
  assert.equal(await ask('push', 'code-3'), null);
});

test('a code send that failed before the reload leaves the next question a plain one', async (t) => {
  const { reload } = await reloadedCodeStep(t, '2fa', async (flow) => {
    flow.provide = async () => {
      throw new TypeError('Failed to fetch');
    };
    await sendCode(flow, '2fa');
  });
  const { ask } = await reload();
  assert.equal(await ask('push', 'code-2'), null);
});

test('a code sent for one kind of question says nothing about another kind', async (t) => {
  const { reload } = await reloadedCodeStep(t, '2fa', (flow) => void sendCode(flow, '2fa'));
  const { ask } = await reload();
  assert.equal(await ask('push', 'mail-1', 'steamguard'), null);
  assert.equal(await ask('push', 'code-2'), null);
});

test('a sign-in clock saved without the sent code keeps its sign-in and its deadline', async (t) => {
  const { storage, key, saved, reload } = await reloadedCodeStep(t, '2fa', () => undefined);
  const { version, deadline, phoneDeadline, sessionId, operationId, challengeId } = saved;
  const { loginId, loginAttempt, codeBoxOpen, codeSentDuringPhoneWait } = saved;
  storage.setItem(
    key,
    JSON.stringify({
      version,
      deadline,
      phoneDeadline,
      sessionId,
      operationId,
      challengeId,
      loginId,
      loginAttempt,
      codeBoxOpen,
      codeSentDuringPhoneWait
    })
  );
  const { flow, ask } = await reload();
  assert.equal(await ask('push', 'code-1'), null);
  assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);
});
