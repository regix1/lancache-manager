import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, stubTimeout, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';
import {
  ACCOUNT,
  ADMIN as WINDOW_ADMIN,
  GUEST as WINDOW_GUEST,
  RATES,
  announceOwn,
  mountWindow,
  openAtRelaxed
} from './refresh-rate-window.mjs';
import { authModule, compileToUrl, compileTree, englishI18n } from './transpile-module.mjs';

/**
 * A refresh-rate pick is shown at once and saved in the background. Saves of two picks run one
 * after another, and a save and a settings read can answer in any order. Once every answer is in,
 * the selector and this browser's polling show the rate the server holds. The shipped provider runs
 * on a hook store with the server's answers given by hand.
 */

const rates = { LIVE: 1000, ULTRA: 2000, STANDARD: 10000, RELAXED: 30000, SLOW: 60000 };
const { isUnansweredError } = await import(
  await compileTree('../src/utils/error.ts', { '@/i18n': englishI18n })
);

/** The shipped provider for one role, with every request held until the test answers it. */
const mountRefreshRates = async (auth, currentPreferences) => {
  const { hooks, draw } = hookStore();
  const ContextValue = inert('ContextValue');
  const requests = [];
  const reconnect = { reload: () => undefined };
  const { url: authUrl } = await authModule(auth.sessionId);
  const { saveInTurn, SAVE_TIMEOUT_MS } = await import(
    await compileToUrl('../src/utils/saveQueue.ts', { '@services/auth.service': authUrl })
  );
  globalThis.fetch = (url, options) =>
    new Promise((resolve) => requests.push({ url, method: options?.method ?? 'GET', resolve }));
  globalThis.window = { dispatchEvent: () => true };
  const { Root: RefreshRates } = await featureTree(
    'src/contexts/RefreshRateContext.tsx',
    'RefreshRateProvider',
    {
      React: { ...React, ...hooks },
      ...hooks,
      i18n: { t: (key) => key },
      APP_EVENTS: { SHOW_TOAST: 'show-toast' },
      REFRESH_RATES: rates,
      ApiService: {
        getJsonFetchOptions: (body, init) => ({ ...init, body: JSON.stringify(body) })
      },
      assertOk: async (response) => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
      },
      getErrorMessage: (error) => error.message,
      isUnansweredError,
      saveInTurn,
      SAVE_TIMEOUT_MS,
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: (_connected, reload) => {
        reconnect.reload = reload;
      },
      useAuth: () => auth,
      useSessionPreferences: () => ({
        currentPreferences,
        error: null,
        resyncPreferences: () => undefined
      }),
      RefreshRateContext: { Provider: ContextValue }
    }
  );
  const published = () => draw(() => RefreshRates({ children: null }))?.props.value;
  const answer = async (request, status, body) => {
    request.resolve(
      new Response(JSON.stringify(body), {
        status,
        headers: { 'Content-Type': 'application/json' }
      })
    );
    await turn();
    await turn();
  };
  const shown = () => {
    const value = published();
    return { shown: value.refreshRate, pollEveryMs: value.getRefreshInterval() };
  };
  return { published, requests, answer, shown, reconnect };
};

const ADMIN = { authMode: 'authenticated', sessionId: 'admin-session', sessionType: 'admin' };
const GUEST = { authMode: 'guest', sessionId: 'guest-session', sessionType: 'guest' };
const GUEST_PREFERENCES = { refreshRate: 'RELAXED', refreshRateLocked: false };

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

test('a pick whose save fails after an earlier pick saved goes back to the earlier pick', async () => {
  const mounted = await mountRefreshRates(ADMIN, null);
  mounted.published();
  await mounted.answer(mounted.requests.shift(), 200, { refreshRate: 'RELAXED' });

  void mounted.published().setRefreshRate('LIVE');
  void mounted.published().setRefreshRate('SLOW');
  const [saveLive] = mounted.requests.splice(0);
  assert.equal(mounted.requests.length, 0, 'SLOW waited for LIVE to finish');
  await mounted.answer(saveLive, 200, {});
  assert.deepEqual(mounted.shown(), { shown: 'SLOW', pollEveryMs: rates.SLOW });
  const [saveSlow] = mounted.requests.splice(0);
  await mounted.answer(saveSlow, 500, {});

  assert.deepEqual(
    mounted.shown(),
    { shown: 'LIVE', pollEveryMs: rates.LIVE },
    'the SLOW save failed, so the screen goes back to LIVE, the rate the server holds'
  );
});

for (const [role, auth, preferences, readUrl, readBody] of [
  ['an admin', ADMIN, null, '/api/system/refresh-rate', { refreshRate: 'RELAXED' }],
  [
    'a guest',
    GUEST,
    GUEST_PREFERENCES,
    '/api/system/default-guest-refresh-rate',
    { locked: false, refreshRate: 'STANDARD' }
  ]
]) {
  test(`for ${role}, a reconnect read during a save that then fails still puts the saved rate back`, async () => {
    const mounted = await mountRefreshRates(auth, preferences);
    mounted.published();
    const mountRead = mounted.requests.shift();
    assert.equal(mountRead.url, readUrl);
    await mounted.answer(mountRead, 200, readBody);
    assert.equal(mounted.shown().shown, 'RELAXED', 'the saved rate was not shown');

    void mounted.published().setRefreshRate('LIVE');
    const [save] = mounted.requests.splice(0);
    assert.equal(save.method, 'PATCH');
    mounted.reconnect.reload();
    const [reconnectRead] = mounted.requests.splice(0);
    assert.equal(reconnectRead.url, readUrl, 'the reconnect sent no settings read');
    // The read is still out when the save fails, so only the save's failure can put the rate back.
    await mounted.answer(save, 500, {});

    assert.deepEqual(
      mounted.shown(),
      { shown: 'RELAXED', pollEveryMs: rates.RELAXED },
      'a reconnect read during the save kept the failed LIVE pick on screen and in the polling'
    );
  });
}

const ALL_ROLES = [
  ['admin', WINDOW_ADMIN],
  ['guest', WINDOW_GUEST],
  ['account', ACCOUNT]
];

const otherWriterPaths = (auth) =>
  auth === WINDOW_ADMIN
    ? ['system push']
    : ['admin rate event', 'admin rate event, then row', 'row of another window'];

const deliverOtherWriter = (client, own, server, auth, via, rate) => {
  if (via === 'system push') {
    server.systemRate = rate;
    client.hub.deliver('SystemRefreshRateChanged', { refreshRate: rate, saveId: null });
  } else if (via === 'admin rate event') {
    client.hub.deliver('GuestRefreshRateUpdated', { sessionId: auth.sessionId, refreshRate: rate });
  } else if (via === 'admin rate event, then row') {
    client.hub.deliver('GuestRefreshRateUpdated', { sessionId: auth.sessionId, refreshRate: rate });
    own.row = { ...own.row, refreshRate: rate };
  } else {
    own.row = { ...own.row, refreshRate: rate };
    client.hub.deliver('UserPreferencesUpdated', {
      sessionId: auth.sessionId,
      preferences: own.row,
      saveId: 'other-1'
    });
  }
};

test('an admin change during two quick picks with the second push before its answer ends on the second pick', async () => {
  const wrong = [];
  for (const [role, auth] of [
    ['guest', WINDOW_GUEST],
    ['account', ACCOUNT]
  ]) {
    for (const via of ['admin rate event', 'admin rate event, then row']) {
      const { client, own, server } = await openAtRelaxed(auth);
      void client.value().setRefreshRate('LIVE');
      await client.settle();
      void client.value().setRefreshRate('SLOW');
      await client.settle();
      const outAtOnce = client.saves.length;
      deliverOtherWriter(client, own, server, auth, via, 'ULTRA');
      const whileWaiting = (await client.shown()).shown;
      const first = client.saves.shift();
      await client.answer(first, 200);
      const second = client.saves.shift();
      announceOwn(client, own, server, auth, 'SLOW', second);
      await client.settle();
      await client.answer(second, 200);
      const ended = await client.shown();
      if (ended.shown !== 'SLOW' || ended.pollEveryMs !== RATES.SLOW || whileWaiting !== 'SLOW') {
        wrong.push(
          `${role}, ${via}: out=${outAtOnce}, whileWaiting=${whileWaiting}, ends=${ended.shown}`
        );
      }
    }
  }
  assert.deepEqual(wrong, [], `server holds SLOW: ${wrong.join('; ')}`);
});

test('one pick answered after 15 s stays with no message', async (t) => {
  const wrong = [];
  const { timeouts } = stubTimeout(t);
  for (const [role, auth] of ALL_ROLES) {
    timeouts.length = 0;
    const { client } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    const out = client.saves.length;
    const save = client.saves.shift();
    await client.answer(save, 200);
    const ended = await client.shown();
    if (
      out !== 1 ||
      timeouts.length !== 1 ||
      timeouts[0] !== 30000 ||
      ended.shown !== 'LIVE' ||
      ended.pollEveryMs !== RATES.LIVE ||
      client.toasts.length !== 0
    ) {
      wrong.push(
        `${role}: out=${out}, timeouts=${JSON.stringify(timeouts)}, ends=${ended.shown}, toasts=${client.toasts.length}`
      );
    }
  }
  assert.deepEqual(wrong, [], `single pick failed: ${wrong.join('; ')}`);
});

test('two quick picks send the second only after the first ends and keep the second shown', async (t) => {
  const wrong = [];
  const { timeouts } = stubTimeout(t);
  for (const [role, auth] of ALL_ROLES) {
    timeouts.length = 0;
    const { client } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    const outWhileFirstRuns = client.saves.length;
    const timeoutsBeforeFirstEnds = [...timeouts];
    const shownBeforeFirstEnds = (await client.shown()).shown;
    const first = client.saves.shift();
    await client.answer(first, 200);
    const outAfterFirstEnds = client.saves.length;
    const timeoutsAfterFirstEnds = [...timeouts];
    const shownAfterFirstEnds = (await client.shown()).shown;
    const second = client.saves.shift();
    await client.answer(second, 200);
    const ended = await client.shown();
    if (
      outWhileFirstRuns !== 1 ||
      timeoutsBeforeFirstEnds.length !== 1 ||
      timeoutsBeforeFirstEnds[0] !== 30000 ||
      shownBeforeFirstEnds !== 'SLOW' ||
      outAfterFirstEnds !== 1 ||
      timeoutsAfterFirstEnds.length !== 2 ||
      timeoutsAfterFirstEnds[1] !== 30000 ||
      shownAfterFirstEnds !== 'SLOW' ||
      ended.shown !== 'SLOW' ||
      ended.pollEveryMs !== RATES.SLOW ||
      client.toasts.length !== 0
    ) {
      wrong.push(
        `${role}: outBefore=${outWhileFirstRuns}, timeoutsBefore=${JSON.stringify(timeoutsBeforeFirstEnds)}, ` +
          `outAfter=${outAfterFirstEnds}, timeoutsAfter=${JSON.stringify(timeoutsAfterFirstEnds)}, ` +
          `shownBefore=${shownBeforeFirstEnds}, shownAfter=${shownAfterFirstEnds}, ends=${ended.shown}, toasts=${client.toasts.length}`
      );
    }
  }
  assert.deepEqual(wrong, [], `queued pick order failed: ${wrong.join('; ')}`);
});

test('an unanswered first pick times out at 30 s with no-answer message and sends the waiting pick', async (t) => {
  const wrong = [];
  const { timeouts, controllers } = stubTimeout(t);
  for (const [role, auth] of ALL_ROLES) {
    timeouts.length = 0;
    controllers.length = 0;
    const { client } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    const outBefore = client.saves.length;
    const shownBefore = (await client.shown()).shown;
    client.saves.shift();
    controllers[0]?.abort(new DOMException('The operation timed out.', 'TimeoutError'));
    await client.settle();
    const shownAfterTimeout = (await client.shown()).shown;
    const outAfter = client.saves.length;
    const toastsAfterTimeout = [...client.toasts];
    const second = client.saves.shift();
    if (second) await client.answer(second, 200);
    const ended = await client.shown();
    const toast = toastsAfterTimeout[0];
    if (
      outBefore !== 1 ||
      shownBefore !== 'SLOW' ||
      shownAfterTimeout !== 'SLOW' ||
      outAfter !== 1 ||
      JSON.stringify(timeouts) !== JSON.stringify([30000, 30000]) ||
      toastsAfterTimeout.length !== 1 ||
      toast?.message !== 'common.refreshRate.title' ||
      toast?.error !== 'common.errors.changeNoAnswer' ||
      ended.shown !== 'SLOW' ||
      ended.pollEveryMs !== RATES.SLOW
    ) {
      wrong.push(
        `${role}: outBefore=${outBefore}, outAfter=${outAfter}, timeouts=${JSON.stringify(timeouts)}, ` +
          `shownAfterTimeout=${shownAfterTimeout}, toasts=${JSON.stringify(toastsAfterTimeout)}, ends=${ended.shown}`
      );
    }
  }
  assert.deepEqual(wrong, [], `unanswered first pick failed: ${wrong.join('; ')}`);
});

test('a refused first pick reports save failed and sends the waiting pick', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    const { client } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    const outBefore = client.saves.length;
    const first = client.saves.shift();
    await client.answer(first, 500);
    const outAfter = client.saves.length;
    const shownAfterRefusal = (await client.shown()).shown;
    const toastsAfterRefusal = [...client.toasts];
    const second = client.saves.shift();
    if (second) await client.answer(second, 200);
    const ended = await client.shown();
    if (
      outBefore !== 1 ||
      outAfter !== 1 ||
      shownAfterRefusal !== 'SLOW' ||
      toastsAfterRefusal.length !== 1 ||
      toastsAfterRefusal[0]?.message !== 'common.refreshRate.errors.saveFailed' ||
      toastsAfterRefusal[0]?.error !== 'HTTP 500' ||
      ended.shown !== 'SLOW' ||
      ended.pollEveryMs !== RATES.SLOW
    ) {
      wrong.push(
        `${role}: outBefore=${outBefore}, outAfter=${outAfter}, shownAfterRefusal=${shownAfterRefusal}, ` +
          `toasts=${JSON.stringify(toastsAfterRefusal)}, ends=${ended.shown}`
      );
    }
  }
  assert.deepEqual(wrong, [], `refused first pick failed: ${wrong.join('; ')}`);
});

test('a stored first pick followed by a refused second pick restores the first pick with save failed', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    const { client } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    const outBefore = client.saves.length;
    const first = client.saves.shift();
    await client.answer(first, 200);
    const outAfter = client.saves.length;
    const second = client.saves.shift();
    await client.answer(second, 500);
    const ended = await client.shown();
    if (
      outBefore !== 1 ||
      outAfter !== 1 ||
      ended.shown !== 'LIVE' ||
      ended.pollEveryMs !== RATES.LIVE ||
      client.toasts.length !== 1 ||
      client.toasts[0]?.message !== 'common.refreshRate.errors.saveFailed' ||
      client.toasts[0]?.error !== 'HTTP 500'
    ) {
      wrong.push(
        `${role}: outBefore=${outBefore}, outAfter=${outAfter}, ends=${ended.shown}, toasts=${JSON.stringify(client.toasts)}`
      );
    }
  }
  assert.deepEqual(wrong, [], `refused second pick failed: ${wrong.join('; ')}`);
});

test('another writer changing the rate while the second pick waits leaves the stored second pick on screen', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    for (const via of otherWriterPaths(auth)) {
      for (const pushFirst of [true, false]) {
        const { client, own, server } = await openAtRelaxed(auth);
        void client.value().setRefreshRate('LIVE');
        await client.settle();
        void client.value().setRefreshRate('SLOW');
        await client.settle();
        deliverOtherWriter(client, own, server, auth, via, 'ULTRA');
        const whileWaiting = (await client.shown()).shown;
        const first = client.saves.shift();
        await client.answer(first, 200);
        const second = client.saves.shift();
        let between = 'SLOW';
        if (pushFirst) {
          announceOwn(client, own, server, auth, 'SLOW', second);
          await client.settle();
          between = (await client.shown()).shown;
          await client.answer(second, 200);
        } else {
          await client.answer(second, 200);
          between = (await client.shown()).shown;
          announceOwn(client, own, server, auth, 'SLOW', second);
          await client.settle();
        }
        const ended = await client.shown();
        if (
          whileWaiting !== 'SLOW' ||
          between !== 'SLOW' ||
          ended.shown !== 'SLOW' ||
          ended.pollEveryMs !== RATES.SLOW ||
          client.toasts.length !== 0
        ) {
          wrong.push(
            `${role}, ${via}, ${pushFirst ? 'push' : 'answer'} first: waiting=${whileWaiting}, between=${between}, ends=${ended.shown}`
          );
        }
      }
    }
  }
  assert.deepEqual(wrong, [], `second pick lost to earlier writer: ${wrong.join('; ')}`);
});

test('another writer changing the rate while the second pick waits leaves the other rate when the second is refused', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    for (const via of otherWriterPaths(auth)) {
      const { client, own, server } = await openAtRelaxed(auth);
      void client.value().setRefreshRate('LIVE');
      await client.settle();
      void client.value().setRefreshRate('SLOW');
      await client.settle();
      deliverOtherWriter(client, own, server, auth, via, 'ULTRA');
      const whileWaiting = (await client.shown()).shown;
      const first = client.saves.shift();
      await client.answer(first, 200);
      const second = client.saves.shift();
      await client.answer(second, 500);
      const ended = await client.shown();
      if (
        whileWaiting !== 'SLOW' ||
        ended.shown !== 'ULTRA' ||
        ended.pollEveryMs !== RATES.ULTRA ||
        client.toasts.length !== 1 ||
        client.toasts[0]?.message !== 'common.refreshRate.errors.saveFailed'
      ) {
        wrong.push(
          `${role}, ${via}: waiting=${whileWaiting}, ends=${ended.shown}, toasts=${JSON.stringify(client.toasts)}`
        );
      }
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `refused second pick did not restore other writer: ${wrong.join('; ')}`
  );
});

test('another writer changing the rate after the second pick was stored wins when its answer arrives', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    for (const via of otherWriterPaths(auth)) {
      const { client, own, server } = await openAtRelaxed(auth);
      void client.value().setRefreshRate('LIVE');
      await client.settle();
      void client.value().setRefreshRate('SLOW');
      await client.settle();
      const first = client.saves.shift();
      await client.answer(first, 200);
      const second = client.saves.shift();
      announceOwn(client, own, server, auth, 'SLOW', second);
      await client.settle();
      deliverOtherWriter(client, own, server, auth, via, 'ULTRA');
      await client.settle();
      await client.answer(second, 200);
      const ended = await client.shown();
      if (
        ended.shown !== 'ULTRA' ||
        ended.pollEveryMs !== RATES.ULTRA ||
        client.toasts.length !== 0
      ) {
        wrong.push(`${role}, ${via}: ends=${ended.shown}, toasts=${client.toasts.length}`);
      }
    }
  }
  assert.deepEqual(wrong, [], `newer writer lost to stored answer: ${wrong.join('; ')}`);
});

test('another person signing in while a pick is out shows that person rate and drops a waiting pick', async () => {
  const wrong = [];
  for (const [from, to, label] of [
    [WINDOW_GUEST, WINDOW_ADMIN, 'guest to admin'],
    [WINDOW_ADMIN, WINDOW_GUEST, 'admin to guest'],
    [ACCOUNT, WINDOW_ADMIN, 'account to admin']
  ]) {
    for (const picks of [['LIVE'], ['LIVE', 'SLOW']]) {
      for (const signOutFirst of [false, true]) {
        const auth = { ...from };
        const own = {
          row: from === WINDOW_ADMIN ? null : { refreshRate: 'RELAXED', refreshRateLocked: false }
        };
        const server = { systemRate: 'STANDARD', guestDefault: 'STANDARD' };
        const client = await mountWindow({ auth, own, server });
        await client.settle();
        for (const pick of picks) {
          void client.value().setRefreshRate(pick);
          await client.settle();
        }
        if (signOutFirst) {
          Object.assign(auth, {
            authMode: 'unauthenticated',
            sessionId: null,
            sessionType: null
          });
          own.row = null;
          await client.settle();
        }
        Object.assign(auth, to);
        own.row = to === WINDOW_ADMIN ? null : { refreshRate: 'ULTRA', refreshRateLocked: false };
        await client.settle();
        const first = client.saves.shift();
        if (first) await client.answer(first, 200);
        const remainingSaves = client.saves.length;
        const ended = await client.shown();
        const current = await client.settle();
        const expected = to === WINDOW_ADMIN ? 'STANDARD' : 'ULTRA';
        if (
          remainingSaves !== 0 ||
          ended.shown !== expected ||
          ended.pollEveryMs !== RATES[expected] ||
          current.systemRate !== 'STANDARD' ||
          client.toasts.length !== 0
        ) {
          wrong.push(
            `${label}, ${picks.join('+')}, ${signOutFirst ? 'signed out first' : 'direct'}: ` +
              `remainingSaves=${remainingSaves}, ends=${ended.shown} (expected ${expected}), ` +
              `systemRate=${current.systemRate}, toasts=${client.toasts.length}`
          );
        }
      }
    }
  }
  assert.deepEqual(wrong, [], `session change did not isolate prior pick: ${wrong.join('; ')}`);
});

test('a late push for a timed-out first pick after the second pick saved keeps the second pick', async (t) => {
  const wrong = [];
  const { controllers } = stubTimeout(t);
  for (const [role, auth] of ALL_ROLES) {
    controllers.length = 0;
    const { client, own, server } = await openAtRelaxed(auth);
    void client.value().setRefreshRate('LIVE');
    await client.settle();
    void client.value().setRefreshRate('SLOW');
    await client.settle();
    const first = client.saves.shift();
    controllers[0]?.abort(new DOMException('The operation timed out.', 'TimeoutError'));
    await client.settle();
    const second = client.saves.shift();
    if (second) {
      announceOwn(client, own, server, auth, 'SLOW', second);
      await client.settle();
      await client.answer(second, 200);
    }
    announceOwn(client, own, server, auth, 'LIVE', first);
    await client.settle();
    const ended = await client.shown();
    if (
      ended.shown !== 'SLOW' ||
      ended.pollEveryMs !== RATES.SLOW ||
      client.toasts.length !== 1 ||
      client.toasts[0]?.message !== 'common.refreshRate.title' ||
      client.toasts[0]?.error !== 'common.errors.changeNoAnswer'
    ) {
      wrong.push(`${role}: ends=${ended.shown}, toasts=${JSON.stringify(client.toasts)}`);
    }
  }
  assert.deepEqual(wrong, [], `late timed-out push replaced newer pick: ${wrong.join('; ')}`);
});

test('a pick whose own push follows another writer and its own answer stays on screen when the next pick is refused', async () => {
  const wrong = [];
  for (const [role, auth] of ALL_ROLES) {
    for (const via of otherWriterPaths(auth)) {
      const { client, own, server } = await openAtRelaxed(auth);
      void client.value().setRefreshRate('LIVE');
      await client.settle();
      deliverOtherWriter(client, own, server, auth, via, 'ULTRA');
      await client.settle();
      const first = client.saves.shift();
      await client.answer(first, 200);
      announceOwn(client, own, server, auth, 'LIVE', first);
      await client.settle();
      void client.value().setRefreshRate('SLOW');
      await client.settle();
      const second = client.saves.shift();
      await client.answer(second, 500);
      const ended = await client.shown();
      if (
        ended.shown !== 'LIVE' ||
        ended.pollEveryMs !== RATES.LIVE ||
        client.toasts.length !== 1 ||
        client.toasts[0]?.message !== 'common.refreshRate.errors.saveFailed'
      ) {
        wrong.push(`${role}, ${via}: ends=${ended.shown}, toasts=${JSON.stringify(client.toasts)}`);
      }
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `refused next pick restored ULTRA instead of LIVE: ${wrong.join('; ')}`
  );
});
