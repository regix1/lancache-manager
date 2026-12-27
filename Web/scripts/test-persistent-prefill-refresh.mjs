import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftConstArrow, liftHookCallback, compileToUrl } from './transpile-module.mjs';
import { failedAttempt, shownText } from './failure-attempt.mjs';
import {
  containerListWait,
  mountContainers,
  NO_LOGIN_STORE,
  steamContainer
} from './scheduled-containers.mjs';

const { mergePrefillRuns, dropUnlistedFinishedRuns } = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);
const { SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY } = await import(
  await compileToUrl(
    '../src/components/features/management/schedules/scheduled-prefill/constants.ts',
    {
      '@components/features/prefill/hooks/prefillConstants': await compileToUrl(
        '../src/components/features/prefill/hooks/prefillConstants.ts'
      )
    }
  )
);

const path =
  'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts';
const arrow = liftHookCallback(path, 'useCallback', 'const nextContainers');
const runServiceSource = liftHookCallback(
  'src/components/features/management/schedules/SchedulesSection.tsx',
  'useCallback',
  'runScheduledPrefillService'
);
const settle = () => new Promise((resolve) => setImmediate(resolve));
const create = () => {
  const calls = [];
  const state = { loading: false, containers: null, error: null };
  const requestRef = { current: null };
  const containersRef = { current: null };
  const load = bindLifted(arrow, {
    mergePrefillRuns,
    dropUnlistedFinishedRuns,
    persistentContainersRequestRef: requestRef,
    persistentContainersRef: containersRef,
    unansweredCancelsRef: { current: new Set() },
    ApiService: {
      getPersistentPrefillContainers: (signal) =>
        new Promise((resolve, reject) => {
          calls.push({ signal, resolve, reject });
        })
    },
    setLoadingPersistentContainers: (value) => {
      state.loading = value;
    },
    setRetryingPersistentContainers: () => undefined,
    setPersistentContainers: (value) => {
      state.containers = typeof value === 'function' ? value(state.containers) : value;
      containersRef.current = state.containers;
    },
    setPersistentError: (value) => {
      state.error = shownText(value);
    },
    failedAttempt,
    isAbortError: (error) => error.name === 'AbortError',
    getErrorMessage: (error) => error.message
  });
  return { calls, state, ref: requestRef, containersRef, load };
};

test('terminal triggers drain after an older downloading snapshot', async () => {
  const run = create();
  const first = run.load();
  const joined = run.load();
  void run.load();
  assert.equal(run.calls.length, 1);
  run.calls[0].resolve([{ activeRunCount: 1 }]);
  await settle();
  assert.equal(run.calls.length, 2);
  assert.equal(run.state.containers[0].activeRunCount, 1);
  assert.equal(run.state.loading, true);
  run.calls[1].resolve([{ activeRunCount: 0 }]);
  await Promise.all([first, joined]);
  assert.equal(run.state.containers[0].activeRunCount, 0);
  assert.equal(run.state.loading, false);
  assert.equal(run.ref.current, null);
});

test('a trigger during the trailing response drains another pass', async () => {
  const run = create();
  const first = run.load();
  void run.load();
  run.calls[0].resolve([]);
  await settle();
  void run.load();
  run.calls[1].resolve([]);
  await settle();
  assert.equal(run.calls.length, 3);
  run.calls[2].resolve([]);
  await first;
  await settle();
  assert.equal(run.calls.length, 3);
  assert.equal(run.state.loading, false);
});

test('close and reopen replaces aborted work and ignores its late response and finalizer', async () => {
  const run = create();
  const closed = new AbortController();
  const first = run.load(closed.signal);
  closed.abort();
  const next = run.load(new AbortController().signal);
  assert.equal(run.calls.length, 2);
  run.calls[0].resolve(['old']);
  await first;
  assert.equal(run.state.containers, null);
  assert.equal(run.state.loading, true);
  assert.notEqual(run.ref.current, null);
  run.calls[1].resolve(['new']);
  await next;
  assert.deepEqual(run.state.containers, ['new']);
  assert.equal(run.state.loading, false);
});

test('aborted callers start nothing and failed requests allow a later reconnect refresh', async () => {
  const run = create();
  const closed = new AbortController();
  closed.abort();
  await run.load(closed.signal);
  assert.equal(run.calls.length, 0);
  const failed = run.load();
  run.calls[0].reject(new Error('offline'));
  await failed;
  assert.equal(run.state.loading, false);
  assert.equal(run.ref.current, null);
  const next = run.load();
  run.calls[1].resolve([{ activeRunCount: 0 }]);
  await next;
  assert.equal(run.state.containers[0].activeRunCount, 0);
});

test('a successful empty snapshot stays loaded through refresh failure without a loading pulse', async () => {
  const run = create();
  const initial = run.load();
  assert.equal(run.state.loading, true);
  run.calls[0].resolve([]);
  await initial;
  assert.deepEqual(run.state.containers, []);
  assert.deepEqual(run.containersRef.current, []);
  assert.equal(run.state.loading, false);

  const refresh = run.load();
  assert.equal(run.state.loading, false);
  assert.deepEqual(run.state.containers, []);
  run.calls[1].reject(new Error('offline'));
  await refresh;

  assert.deepEqual(run.state.containers, []);
  assert.equal(run.state.error, 'offline');
  assert.equal(run.state.loading, false);
});

test('a pending refresh runs after the superseded request fails', async () => {
  const run = create();
  const first = run.load();
  const joined = run.load();
  run.calls[0].reject(new Error('superseded failure'));
  await settle();

  assert.equal(run.calls.length, 2);
  assert.equal(run.state.error, null);
  run.calls[1].resolve([{ activeRunCount: 0 }]);
  await Promise.all([first, joined]);

  assert.equal(run.state.containers[0].activeRunCount, 0);
  assert.equal(run.state.error, null);
  assert.equal(run.ref.current, null);
});

const runSavedService = ({ request, notifications, pending, order }) =>
  bindLifted(runServiceSource, {
    ApiService: {
      runScheduledPrefillService: async (...args) => {
        order.push(['request', ...args]);
        return request();
      }
    },
    markStarting: (key) => pending.add(key),
    clearPending: (key) => pending.delete(key),
    notifyError: (message, error) => notifications.push({ message, error }),
    isUnansweredError: () => false,
    SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY,
    t: (key, options) => (options ? `${key}(${options.service})` : key)
  });

test('saved-row run dispatches its exact service and schedule', async () => {
  const order = [];
  const notifications = [];
  const pending = new Set();
  const run = runSavedService({
    request: async () => ({ alreadyRunning: false }),
    notifications,
    pending,
    order
  });
  await run('Steam', 'schedule-7');
  assert.deepEqual(order, [['request', 'Steam', 'schedule-7']]);
  assert.deepEqual([...pending], ['Steam:schedule-7']);
  assert.deepEqual(notifications, []);
});

test('an already-running saved row draws no popup and stays pending', async () => {
  const notifications = [];
  const pending = new Set();
  const run = runSavedService({
    request: async () => ({ alreadyRunning: true }),
    notifications,
    pending,
    order: []
  });
  await run('Steam', 'schedule-7');
  // The platform's own card answers; the row waits for server truth.
  assert.deepEqual(notifications, []);
  assert.deepEqual([...pending], ['Steam:schedule-7']);
});

test('successful list retry clears the previous transport error', async () => {
  const run = create();
  const failed = run.load();
  run.calls[0].reject(new Error('offline'));
  await failed;
  assert.equal(run.state.error, 'offline');
  const request = run.load();
  run.calls[1].resolve([{ isAuthenticated: false }]);
  await request;
  assert.equal(run.state.error, null);
  assert.equal(run.state.containers[0].isAuthenticated, false);
});

test('saved-row refusal clears only its pending row and survives successful trailing refresh', async () => {
  const run = create();
  const notifications = [];
  const pendingRows = new Set(['Steam:sibling']);
  const order = [];
  const refusal = new Error('Log in first');
  const request = run.load();
  const dispatch = runSavedService({
    request: async () => {
      throw refusal;
    },
    notifications,
    pending: pendingRows,
    order
  });
  const refused = dispatch('Steam', 'schedule-7');
  void run.load();
  await settle();
  assert.equal(run.calls.length, 1);
  assert.equal(run.ref.current.again, true);
  run.calls[0].resolve([{ isAuthenticated: true }]);
  await settle();
  assert.equal(run.calls.length, 2);
  assert.equal(run.state.error, null);
  run.calls[1].resolve([{ isAuthenticated: false }]);
  await Promise.all([request, refused]);
  assert.equal(run.state.containers[0].isAuthenticated, false);
  assert.deepEqual([...pendingRows], ['Steam:sibling']);
  // One popup: the title names the platform, and the refusal is its second line.
  assert.deepEqual(notifications, [
    {
      message:
        'management.schedules.runNowFailed(management.schedules.services.scheduledPrefill.config.services.steam)',
      error: refusal
    }
  ]);
  assert.deepEqual(order, [['request', 'Steam', 'schedule-7']]);
});

test('a container refresh drops the finished runs the server no longer lists and keeps running ones', async () => {
  const runOf = (runId, state) => ({
    runId,
    sessionId: 'session',
    daemonInstanceId: 'daemon',
    snapshot: { sequence: 3, startedAt: `2026-09-12T10:00:0${runId}Z`, state },
    progress: null,
    cancelRequested: false
  });
  const run = create();
  run.state.containers = [
    { sessionId: 'session', runs: [runOf('1', 'failed'), runOf('2', 'downloading')] }
  ];
  const deleted = run.load();
  run.calls[0].resolve([{ sessionId: 'session', runs: [] }]);
  await deleted;
  assert.deepEqual(
    run.state.containers[0].runs.map((entry) => entry.runId),
    ['2']
  );

  run.state.containers = [{ sessionId: 'session', runs: [runOf('1', 'completed')] }];
  const kept = run.load();
  run.calls[1].resolve([{ sessionId: 'session', runs: [runOf('1', 'completed')] }]);
  await kept;
  assert.deepEqual(
    run.state.containers[0].runs.map((entry) => entry.runId),
    ['1']
  );
});

test('a refresh asked while a slow list request is out still shows that answer', async () => {
  const run = create();
  const first = run.load();
  assert.equal(run.state.loading, true);
  // Each list read makes the server push a session update, which asks for another load.
  void run.load();
  run.calls[0].resolve([{ sessionId: 'session', runs: [] }]);
  await settle();
  assert.deepEqual(run.state.containers, [{ sessionId: 'session', runs: [] }]);
  assert.equal(run.calls.length, 2);
  void run.load();
  run.calls[1].resolve([{ sessionId: 'session', activeRunCount: 1, runs: [] }]);
  await settle();
  assert.equal(run.state.containers[0].activeRunCount, 1);
  assert.equal(run.calls.length, 3);
  run.calls[2].resolve([{ sessionId: 'session', activeRunCount: 0, runs: [] }]);
  await first;
  await settle();
  assert.equal(run.state.containers[0].activeRunCount, 0);
  assert.equal(run.state.loading, false);
});

test('a Stop settles while every slow list answer queues the next read', async () => {
  const actSource = liftConstArrow(path, 'act');
  const throttleSource = liftHookCallback(
    'src/hooks/useRefreshThrottle.ts',
    'useCallback',
    'MIN_REFRESH_INTERVAL_MS'
  );
  const pushSource = liftHookCallback(
    'src/components/features/management/schedules/scheduled-prefill/usePersistentPrefillContainerSignalR.ts',
    'useEffect',
    'throttleRefresh'
  );
  // Live refresh interval 500 ms, list answers 600 ms, and each read makes the server push a session
  // update 10 ms in, so the list loop never runs dry.
  const interval = 500;
  const answerMs = 600;
  let clock = 1_000_000;
  const timers = [];
  let nextTimerId = 1;
  const setTimer = (fn, ms) => {
    const id = nextTimerId++;
    timers.push({ id, at: clock + ms, fn });
    return id;
  };
  const clearTimer = (id) => {
    const index = timers.findIndex((timer) => timer.id === id);
    if (index >= 0) timers.splice(index, 1);
  };
  const handlers = [];
  const containersRef = { current: null };
  const load = bindLifted(arrow, {
    mergePrefillRuns,
    dropUnlistedFinishedRuns,
    persistentContainersRequestRef: { current: null },
    persistentContainersRef: containersRef,
    ApiService: {
      getPersistentPrefillContainers: () => {
        setTimer(() => handlers.forEach((handler) => handler({ isPersistent: true })), 10);
        return new Promise((resolve) =>
          setTimer(() => resolve([{ sessionId: 'session', runs: [] }]), answerMs)
        );
      }
    },
    setLoadingPersistentContainers: () => undefined,
    setRetryingPersistentContainers: () => undefined,
    setPersistentContainers: (update) => {
      containersRef.current = update(containersRef.current);
    },
    setPersistentError: () => undefined,
    isAbortError: () => false,
    getErrorMessage: String
  });
  const actions = { current: {} };
  const attempts = { current: new Map() };
  const act = bindLifted(actSource, {
    privateAvailabilityIdentity: 'me',
    privateAvailabilityIdentityRef: { current: 'me' },
    attempts,
    view: { current: 'view' },
    persistentContainerByServiceRef: { current: new Map([['steam', { sessionId: 'session' }]]) },
    getPersistentServiceId: () => 'steam',
    setActions: (update) => {
      actions.current = update(actions.current);
    },
    setErrors: () => undefined,
    setErrorActions: () => undefined,
    waitForContainerList: containerListWait({ setTimeout: setTimer, clearTimeout: clearTimer }),
    loadPersistentContainers: load,
    getErrorMessage: String
  });
  const throttleRefresh = bindLifted(throttleSource, {
    getIntervalRef: { current: () => interval },
    MIN_REFRESH_INTERVAL_MS: 500,
    timerRef: { current: null },
    lastRunAtRef: { current: 0 },
    Date: { now: () => clock },
    setTimeout: setTimer,
    clearTimeout: clearTimer
  });
  bindLifted(pushSource, {
    enabled: true,
    enabledRef: { current: true },
    throttleRefresh,
    onRefreshRef: { current: () => void load() },
    PERSISTENT_PREFILL_CONTAINER_SIGNALR_EVENTS: ['SteamDaemonSessionUpdated'],
    on: (_name, handler) => handlers.push(handler),
    off: () => undefined
  })();
  const runUntil = async (until) => {
    while (timers.length > 0) {
      timers.sort((left, right) => left.at - right.at);
      if (timers[0].at > until) break;
      const timer = timers.shift();
      clock = timer.at;
      timer.fn();
      for (let i = 0; i < 30; i++) await Promise.resolve();
    }
    clock = until;
  };

  void load();
  await runUntil(clock + 3000);
  let stopSettled = false;
  let stops = 0;
  void act('steam', 'stop', async () => {
    stops += 1;
  }).then(() => {
    stopSettled = true;
  });
  await runUntil(clock + 10_000);

  assert.equal(stops, 1);
  assert.equal(stopSettled, true);
  assert.equal(actions.current.steam, undefined);
  assert.equal(attempts.current.has('steam'), false);

  void act('steam', 'stop', async () => {
    stops += 1;
  });
  await runUntil(clock + 1000);
  assert.equal(stops, 2);
});

/** The card of a signed-in container whose Log out was refused, with the refusal on it. */
const refusedLogout = async (t) => {
  const signedIn = { ...steamContainer('session'), isAuthenticated: true };
  const card = mountContainers([signedIn], NO_LOGIN_STORE);
  t.after(card.unmount);
  card.api.logoutPersistentPrefillContainer = async () => {
    throw new Error('no answer to the sign-out');
  };
  const state = await card.settle();
  await state.handleLogoutPersistent('steam');
  const shown = await card.settle();
  assert.equal(shown.errors.steam, 'no answer to the sign-out');
  return { card, shown, signedIn };
};

test('a status that could not be read keeps the error of a failed Log out', async (t) => {
  const { card, shown, signedIn } = await refusedLogout(t);
  const unread = { ...signedIn, isAuthenticated: false, authUnknown: true };
  let state = await card.reload(shown, [unread]);
  assert.equal(state.errors.steam, 'no answer to the sign-out');

  state = await card.reload(state, [{ ...unread, authUnknown: false }]);
  assert.equal(state.errors.steam, undefined, 'a signed-out account still shows the error');
});

test('a status that reads signed out removes the error of a failed Log out', async (t) => {
  const { card, shown, signedIn } = await refusedLogout(t);
  const state = await card.reload(shown, [{ ...signedIn, isAuthenticated: false }]);
  assert.equal(state.errors.steam, undefined);
});

const ALREADY_RUNNING = 'errors.conflict.duplicate';
const PRESS = {
  start: (state) => state.handleStartPersistent('steam'),
  stop: (state) => state.handleStopPersistent('steam'),
  logout: (state) => state.handleLogoutPersistent('steam'),
  login: (state) => state.handlePersistentLogin('steam', false)
};

/**
 * The card of a signed-in container whose Start, Stop and Log out wait for the test. `sent` holds
 * each request; `press` presses a button on the card as it is drawn now, `settled` draws it again.
 */
const heldCard = async (t, container = {}, bindings = {}) => {
  const signedIn = { ...steamContainer('session'), isAuthenticated: true, ...container };
  const card = mountContainers([signedIn], { ...NO_LOGIN_STORE, ...bindings });
  t.after(card.unmount);
  const sent = [];
  const send = (action, body) => () =>
    new Promise((resolve, reject) => {
      sent.push({ action, answer: () => resolve(body), refuse: reject });
    });
  card.api.startPersistentPrefillContainer = send('start');
  card.api.stopPersistentPrefillContainer = send('stop');
  card.api.logoutPersistentPrefillContainer = send('logout', { forgotten: true });
  const settled = async () => {
    await card.settle();
    await settle();
    return card.settle();
  };
  const press = async (action) => {
    void PRESS[action](card.draw());
    return settled();
  };
  await settled();
  return { card, sent, signedIn, press, settled };
};
const busyIn = (state) => Object.fromEntries(Object.entries(state.actions).filter(([, v]) => v));

for (const running of ['start', 'stop', 'logout'])
  for (const pressed of Object.keys(PRESS).filter((action) => action !== running))
    test(`a press on ${pressed} while ${running} runs says that an operation is in progress`, async (t) => {
      // A failed Start leaves the card of a container that runs, so a Start is pressed on a stopped one.
      const { sent, press, settled } = await heldCard(t, { isRunning: running !== 'start' });
      await press(running);
      let state = await press(pressed);
      assert.equal(state.errors.steam, ALREADY_RUNNING);
      assert.equal(state.errorActions.steam, undefined, 'the message is taken for a failed action');
      assert.deepEqual(busyIn(state), { steam: running }, 'another button is busy');
      assert.equal(sent.length, 1, `${pressed} sent a request`);

      sent[0].answer();
      state = await settled();
      assert.equal(state.errors.steam, undefined, 'the message outlived the running action');
      assert.deepEqual(busyIn(state), {});

      // The next action runs, and a refusal of it replaces the message.
      await press(running);
      await press(pressed);
      sent[1].refuse(new Error('refused'));
      state = await settled();
      assert.equal(state.errors.steam, 'refused');
      assert.equal(state.errorActions.steam, running);
    });

test('a second press on the running action adds nothing', async (t) => {
  for (const action of ['start', 'stop', 'logout']) {
    const { sent, press } = await heldCard(t);
    await press(action);
    const state = await press(action);
    assert.equal(state.errors.steam, undefined);
    assert.deepEqual(busyIn(state), { steam: action });
    assert.equal(sent.length, 1);
  }
});

test('a press on a card drawn for another account stays silent', async (t) => {
  const access = { authenticationEnabled: false, isLoading: false, accountId: 'first' };
  const { card, sent, press, settled } = await heldCard(t, {}, { useAuth: () => access });
  await press('logout');
  const earlier = card.draw();
  access.accountId = 'second';
  card.draw();
  await PRESS.stop(earlier);
  const state = await settled();
  assert.equal(state.errors.steam, undefined);
  assert.equal(sent.length, 1);
});

// The card takes the error of a failed action away once the list shows that it is out of date. The
// message is no such error, so the same list leaves it on the card.
for (const [failed, running, container, later] of [
  ['start', 'stop', { isRunning: false }, { isRunning: true }],
  ['stop', 'logout', {}, { sessionId: 'newer' }],
  ['logout', 'stop', {}, { isAuthenticated: false }]
])
  test(`an earlier failed ${failed} does not take the message away early`, async (t) => {
    const { card, sent, signedIn, press, settled } = await heldCard(t, container);
    await press(failed);
    sent[0].refuse(new Error('refused'));
    assert.equal((await settled()).errors.steam, 'refused');
    await press(running);
    await press(failed);
    const state = await card.reload(card.draw(), [{ ...signedIn, ...later }]);
    assert.equal(state.errors.steam, ALREADY_RUNNING);
    assert.deepEqual(busyIn(state), { steam: running });
  });

for (const reads of ['answers', 'fails'])
  test(`the message of a press during the list read after a Stop ends with the Stop when that read ${reads}`, async (t) => {
    const { card, sent, press, settled } = await heldCard(t);
    await press('stop');
    sent[0].refuse(new Error('removal failed'));
    await settled();

    const lists = [];
    card.api.getPersistentPrefillContainers = () =>
      new Promise((resolve, reject) => lists.push({ resolve, reject }));
    await press('stop');
    sent[1].answer();
    let state = await settled();
    assert.equal(lists.length, 1);
    assert.equal(state.errors.steam, 'removal failed', 'the error left before the list was read');
    state = await press('logout');
    assert.equal(state.errors.steam, ALREADY_RUNNING);
    assert.deepEqual(busyIn(state), { steam: 'stop' });

    if (reads === 'answers') lists[0].resolve([{ ...steamContainer('session') }]);
    else lists[0].reject(new Error('list failed'));
    state = await settled();
    assert.equal(state.errors.steam, undefined, 'the message outlived the Stop');
    assert.deepEqual(busyIn(state), {});
    assert.equal(state.persistentError?.text, reads === 'fails' ? 'list failed' : undefined);

    await press('logout');
    assert.deepEqual(
      sent.map(({ action }) => action),
      ['stop', 'stop', 'logout']
    );
  });
