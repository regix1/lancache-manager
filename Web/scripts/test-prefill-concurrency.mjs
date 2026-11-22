import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, bindLifted, liftHookCallback, liftConstArrow } from './transpile-module.mjs';
import { moduleUrl } from './transpile-module.mjs';
import { failedAttempt } from './failure-attempt.mjs';

const {
  mergePrefillRuns,
  dropUnlistedFinishedRuns,
  applyPrefillRunProgress,
  getPrefillRunProgress,
  canStartPrefill,
  prefillRunKey,
  retainPrefillCompletions,
  isPrefillRunActive
} = await import(await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts'));
const features = [
  'concurrentPrefill',
  'operationProgress',
  'targetedCancel',
  'inlineSelection',
  'activeOperations'
];

test('completion identity retention expires at 24 hours and caps at 256 entries', () => {
  const now = 200000000;
  const entries = Array.from({ length: 260 }, (_, index) => ({
    key: String(index),
    completedAt: now - index,
    dismissed: index === 1
  }));
  const kept = retainPrefillCompletions(
    [...entries, { key: 'expired', completedAt: now - 86400000, dismissed: true }],
    now
  );
  assert.equal(kept.length, 256);
  assert.equal(
    kept.some((entry) => entry.key === 'expired'),
    false
  );
  assert.equal(kept.find((entry) => entry.key === '1').dismissed, true);
  assert.deepEqual(retainPrefillCompletions(null, now), []);
  assert.deepEqual(
    retainPrefillCompletions([null, {}, { key: 'future', completedAt: now + 1 }], now),
    []
  );
  assert.equal(prefillRunKey({ sessionId: 's1', daemonInstanceId: 'd1', runId: 'r1' }), 's1:d1:r1');
  assert.notEqual(
    prefillRunKey({ sessionId: 's1', daemonInstanceId: 'd1', runId: 'r1' }),
    prefillRunKey({ sessionId: 's1', daemonInstanceId: 'd2', runId: 'r1' })
  );
});
const run = (id, sequence = 1, state = 'downloading') => ({
  runId: id,
  sessionId: 'session',
  daemonInstanceId: 'daemon',
  options: {
    appIds: [id],
    selection: 'selected',
    operatingSystems: ['windows'],
    force: false,
    maxConcurrency: 4
  },
  snapshot: {
    operationId: id,
    daemonInstanceId: 'daemon',
    sequence,
    startedAt: `2026-09-12T10:00:0${id}Z`,
    updatedAt: '2026-09-12T10:01:00Z',
    state,
    totalApps: 3,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    canceledApps: 0,
    skippedApps: 0,
    bytesTransferred: 12,
    selectionResolved: true
  },
  recovering: false,
  cancelRequested: false,
  historyIncomplete: false
});
const progress = (id, sequence, state = 'downloading') => ({
  operationId: id,
  daemonInstanceId: 'daemon',
  sequence,
  state,
  currentAppId: id,
  currentAppName: `Game ${id}`,
  bytesDownloaded: 23,
  totalBytes: 100,
  totalBytesTransferred: 123,
  percentComplete: 23,
  bytesPerSecond: 10,
  elapsedSeconds: 3,
  totalApps: 3,
  updatedApps: 1,
  alreadyUpToDate: 0,
  failedApps: 0,
  skippedApps: 1,
  canceledApps: 0
});

test('interleaved runs preserve sibling objects, counts and actual bytes', () => {
  const initial = [run('1'), run('2'), run('3')];
  const next = applyPrefillRunProgress(initial, progress('2', 2));
  assert.equal(next[0], initial[0]);
  assert.equal(next[2], initial[2]);
  assert.equal(next[1].snapshot.bytesTransferred, 123);
  assert.equal(getPrefillRunProgress(next[1]).skippedApps, 1);
  assert.equal(getPrefillRunProgress(next[1]).currentAppId, '2');
});

test('late progress, wrong daemon, duplicate terminals and old recovery cannot revive a run', () => {
  const initial = [run('1', 8, 'canceled'), run('2', 4), run('3', 1)];
  for (const event of [
    progress('1', 9),
    progress('2', 3),
    { ...progress('2', 9), daemonInstanceId: 'old' }
  ]) {
    const next = applyPrefillRunProgress(initial, event);
    assert.deepEqual(next, initial);
    assert.equal(next[0], initial[0]);
    assert.equal(next[1], initial[1]);
  }
  const recovered = mergePrefillRuns(initial, [run('1', 9), run('2', 2)]);
  assert.equal(recovered[0], initial[0]);
  assert.equal(recovered[1], initial[1]);
  assert.equal(recovered[2], initial[2]);
});

test('recovery retains original identity and pending cancellation through equal-sequence snapshots', () => {
  const pending = { ...run('1', 4), cancelRequested: true, recovering: true };
  const next = mergePrefillRuns([pending], [run('1', 4)])[0];
  assert.equal(next.runId, '1');
  assert.equal(next.snapshot.startedAt, pending.snapshot.startedAt);
  assert.equal(next.cancelRequested, true);
  assert.equal(next.recovering, false);
  const terminal = mergePrefillRuns(
    [next],
    [{ ...run('1', 5, 'failed'), historyIncomplete: true }]
  )[0];
  assert.equal(terminal.cancelRequested, false);
  assert.equal(terminal.historyIncomplete, true);
  assert.equal(isPrefillRunActive(terminal), false);
});

test('capacity uses the shared three-run inventory', () => {
  const runs = [run('1'), run('2'), run('3')];
  assert.equal(canStartPrefill({ features, runs, maxConcurrentRuns: 4 }), true);
  assert.equal(canStartPrefill({ features, runs, maxConcurrentRuns: 3 }), false);
  assert.equal(canStartPrefill({ features, runs, maxConcurrentRuns: 4, recovering: true }), false);
  assert.equal(
    canStartPrefill({ features, runs: [{ ...runs[0], recovering: true }], maxConcurrentRuns: 4 }),
    false
  );
});

test('preparing and recovered terminals never manufacture an item or successful transferred bytes', () => {
  const preparing = run('1', 1, 'preparing');
  assert.equal(getPrefillRunProgress(preparing).currentAppId, '');
  const skipped = {
    ...preparing,
    snapshot: { ...preparing.snapshot, state: 'completed', skippedApps: 3, bytesTransferred: 0 }
  };
  assert.equal(getPrefillRunProgress(skipped).updatedApps, 0);
  assert.equal(getPrefillRunProgress(skipped).skippedApps, 3);
  const recovering = { ...run('2'), recovering: true, progress: progress('2', 1) };
  assert.equal(getPrefillRunProgress(recovering).state, 'reconnecting');
  assert.equal(getPrefillRunProgress(recovering).bytesPerSecond, 0);
  const downloading = applyPrefillRunProgress([run('1')], progress('1', 2));
  const nextItem = applyPrefillRunProgress(downloading, {
    ...progress('1', 3, 'preparing'),
    currentAppId: '',
    currentAppName: undefined
  });
  assert.equal(getPrefillRunProgress(nextItem[0]).currentAppId, '');
  assert.equal(nextItem[0].snapshot.currentItem, null);
  const restored = {
    ...run('1'),
    snapshot: {
      ...run('1').snapshot,
      currentItem: {
        appId: '1',
        state: 'downloading',
        sequence: 1,
        bytesTransferred: 30,
        totalBytes: 100
      }
    }
  };
  assert.equal(getPrefillRunProgress(restored).percentComplete, 30);
});

test('targeted cancel waits for server terminal without affecting siblings or arming legacy watchdog', async () => {
  let runs = [run('1'), run('2'), run('3')];
  const runsRef = { current: runs };
  const cancelRunsRef = { current: new Set() };
  const calls = [];
  let release;
  const pending = new Promise((resolve) => {
    release = resolve;
  });
  const cancel = bindLifted(
    liftHookCallback(
      'src/components/features/prefill/hooks/usePrefillSignalR.ts',
      'useCallback',
      "'CancelPrefillRunAsync'"
    ),
    {
      hubConnection: {
        current: {
          invoke: async (...args) => {
            calls.push(args);
            await pending;
          }
        }
      },
      sessionRef: { current: { id: 'session' } },
      runsRef,
      cancelRunsRef,
      isPrefillRunActive,
      updateRuns: (next) => {
        runs = mergePrefillRuns(runs, next);
        runsRef.current = runs;
      },
      setRunErrors: () => undefined,
      refreshRuns: async () => undefined,
      t: (key) => key
    }
  );
  const sibling = runs[1];
  const request = cancel('1');
  await cancel('1');
  assert.equal(runs[0].cancelRequested, true);
  assert.equal(runs[1], sibling);
  assert.deepEqual(calls, [['CancelPrefillRunAsync', 'session', '1']]);
  release();
  await request;
  assert.equal(runs[0].cancelRequested, true);
  assert.equal(runs[1], sibling);
});

test('persistent cancellation targets the selected run while another cancel is pending', async () => {
  let pendingIds = [];
  const calls = [];
  const releases = [];
  const container = { sessionId: 'session', isRunning: true, runs: [run('1'), run('2'), run('3')] };
  const cancel = bindLifted(
    liftConstArrow(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'handleCancelPersistentDownload'
    ),
    {
      getPersistentServiceId: () => 'Steam',
      persistentContainerByService: new Map([['Steam', container]]),
      cancelingRunsRef: { current: new Set() },
      isPrefillRunActive,
      setCancelingRunIds: (ids) => {
        pendingIds = ids;
      },
      setRunErrors: () => undefined,
      setPersistentContainers: (update) => update([container]),
      getErrorMessage: (error) => error.message,
      ApiService: {
        cancelPersistentPrefill: (...args) =>
          new Promise((resolve) => {
            calls.push(args);
            releases.push(resolve);
          })
      },
      loadPersistentContainers: async () => undefined
    }
  );
  const first = cancel('steam', '1');
  const duplicate = cancel('steam', '1');
  const second = cancel('steam', '2');
  assert.deepEqual(pendingIds, ['1', '2']);
  await duplicate;
  assert.deepEqual(calls, [
    ['Steam', 'session', '1'],
    ['Steam', 'session', '2']
  ]);
  releases[0]();
  await first;
  assert.deepEqual(pendingIds, ['2']);
  releases[1]();
  await second;
  assert.deepEqual(pendingIds, []);
});

test('a persistent run cancel keeps the earlier error on screen until the cancel answers', async () => {
  const earlier = { text: 'earlier', attempt: 1 };
  let runErrors = { 1: earlier };
  let release;
  let fail = false;
  const container = { sessionId: 'session', isRunning: true, runs: [run('1')] };
  const cancel = bindLifted(
    liftConstArrow(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'handleCancelPersistentDownload'
    ),
    {
      getPersistentServiceId: () => 'Steam',
      persistentContainerByService: new Map([['Steam', container]]),
      cancelingRunsRef: { current: new Set() },
      isPrefillRunActive,
      setCancelingRunIds: () => undefined,
      setRunErrors: (update) => {
        runErrors = update(runErrors);
      },
      setPersistentContainers: (update) => update([container]),
      getErrorMessage: (error) => error.message,
      failedAttempt,
      ApiService: {
        cancelPersistentPrefill: () =>
          new Promise((resolve, reject) => {
            release = () => (fail ? reject(new Error('refused')) : resolve());
          })
      },
      loadPersistentContainers: async () => undefined
    }
  );
  const succeeded = cancel('steam', '1');
  assert.equal(runErrors['1'], earlier);
  release();
  await succeeded;
  assert.equal(runErrors['1'], null);

  runErrors = { 1: earlier };
  fail = true;
  const refused = cancel('steam', '1');
  assert.equal(runErrors['1'], earlier);
  release();
  await refused;
  assert.deepEqual(
    runErrors['1'],
    { text: 'refused', attempt: 2 },
    'a refusal is a new failure, even with the same text'
  );
});

test('a Prefill tab run cancel keeps the earlier error on screen until the cancel answers', async () => {
  let runs = [run('1')];
  const runsRef = { current: runs };
  let runErrors = { 1: 'earlier' };
  let release;
  const pending = new Promise((resolve) => {
    release = resolve;
  });
  const cancel = bindLifted(
    liftHookCallback(
      'src/components/features/prefill/hooks/usePrefillSignalR.ts',
      'useCallback',
      "'CancelPrefillRunAsync'"
    ),
    {
      hubConnection: { current: { invoke: async () => pending } },
      sessionRef: { current: { id: 'session' } },
      runsRef,
      cancelRunsRef: { current: new Set() },
      isPrefillRunActive,
      updateRuns: (next) => {
        runs = mergePrefillRuns(runs, next);
        runsRef.current = runs;
      },
      setRunErrors: (update) => {
        runErrors = update(runErrors);
      },
      refreshRuns: async () => undefined,
      t: (key) => key
    }
  );
  const request = cancel('1');
  assert.equal(runErrors['1'], 'earlier');
  release();
  await request;
  assert.equal(runErrors['1'], '');
});

test('terminal completion storage deduplicates identities and dismisses only the selected run', () => {
  let completions = [];
  const completionsRef = { current: [] };
  const storage = new Map();
  const bindings = {
    completionsRef,
    prefillRunKey,
    retainPrefillCompletions,
    isPrefillRunActive,
    mergePrefillRuns,
    RUN_COMPLETIONS_KEY: 'runs',
    sessionStore: { setJSON: (key, value) => storage.set(key, structuredClone(value)) },
    setRunCompletions: (update) => {
      completions = update(completions);
    }
  };
  const source = 'src/contexts/PrefillContext.tsx';
  const record = bindLifted(
    liftHookCallback(source, 'useCallback', 'if (isPrefillRunActive(run))'),
    bindings
  );
  const dismiss = bindLifted(liftHookCallback(source, 'useCallback', 'dismissed: true'), bindings);
  const isDismissed = bindLifted(
    liftHookCallback(source, 'useCallback', 'entry.key === prefillRunKey(run) && entry.dismissed'),
    bindings
  );
  const first = run('1', 3, 'completed');
  const second = run('2', 4, 'failed');
  record(first);
  record(second);
  record(structuredClone(first));
  assert.equal(completions.length, 2);
  assert.equal(storage.get('runs').length, 2);
  dismiss(first);
  assert.deepEqual(
    completions.map((entry) => entry.runId),
    ['2']
  );
  assert.equal(isDismissed(first), true);
  assert.equal(isDismissed(second), false);
  record(first);
  assert.deepEqual(
    completions.map((entry) => entry.runId),
    ['2']
  );
  assert.equal(storage.get('runs').length, 2);
});

/** The Prefill tab's SignalR handlers, compiled with their imports stubbed. */
const loadEventHandlers = async () => {
  const constants = await compileToUrl(
    '../src/components/features/prefill/hooks/prefillConstants.ts'
  );
  const { getEventName } = await import(constants);
  const { registerPrefillEventHandlers } = await import(
    await compileToUrl('../src/components/features/prefill/hooks/usePrefillEventHandlers.ts', {
      '@utils/formatters': moduleUrl('export const formatBytes = String;'),
      '../types': moduleUrl('export const formatDurationFromSeconds = String;'),
      '@/i18n': moduleUrl('export default {t: (key) => key};'),
      './prefillConstants': constants,
      './prefillTypes': await compileToUrl(
        '../src/components/features/prefill/hooks/prefillTypes.ts'
      ),
      '@utils/constants': moduleUrl('export const STORAGE_KEYS = {};'),
      '@utils/storage': moduleUrl('export const sessionStore = {};')
    })
  );
  return { getEventName, registerPrefillEventHandlers };
};

test('a Prefill tab reacts only to its own session sign-in state', async () => {
  const { getEventName, registerPrefillEventHandlers } = await loadEventHandlers();
  const handlers = new Map();
  const states = [];
  registerPrefillEventHandlers(
    {
      on: (name, fn) => handlers.set(name, fn),
      onreconnecting: () => undefined,
      onreconnected: () => undefined
    },
    {
      serviceId: 'steam',
      sessionRef: { current: { id: 'A' } },
      onAuthStateChanged: (state) => states.push(state)
    }
  );
  const onAuthState = handlers.get(getEventName('AuthStateChanged', 'steam'));

  // Another session signing in, or being asked for a password, is not this tab's business.
  onAuthState({ sessionId: 'B', authState: 'Authenticated' });
  onAuthState({ sessionId: 'B', authState: 'PasswordRequired' });
  assert.deepEqual(states, []);

  onAuthState({ sessionId: 'A', authState: 'Authenticated' });
  assert.deepEqual(states, ['Authenticated']);
});

test('a refused sign-in shows its reason in the dialog and draws no popup of its own', () => {
  const effect = liftHookCallback(
    'src/hooks/usePrefillSteamAuth.ts',
    'useEffect',
    'handleAuthStateChanged'
  );
  const handlers = new Map();
  const popups = [];
  const errors = [];
  const noop = () => undefined;
  bindLifted(effect, {
    hubConnection: { on: (name, fn) => handlers.set(name, fn), off: noop },
    sessionId: 'A',
    serviceId: 'steam',
    getEventName: (name) => name,
    hasStartedAuthRef: { current: true },
    loginAttemptRef: { current: null },
    isOtherAttempt: () => false,
    loginEpochRef: { current: 0 },
    retiredChallengeIdsRef: { current: new Set() },
    waitRef: { current: null },
    deviceConfirmationTimeoutRef: { current: null },
    isWaitingForDeviceConfirmationRef: { current: false },
    finishAuthStep: noop,
    setLoginDeadline: noop,
    setPendingChallenge: noop,
    setWaitingForMobileConfirmation: noop,
    setNeedsDeviceCode: noop,
    setNeedsTwoFactor: noop,
    setNeedsEmailCode: noop,
    setNeedsAuthorizationCode: noop,
    setPassword: noop,
    setLoading: noop,
    t: (key) => key,
    addNotification: (notice) => popups.push(notice),
    setError: (message) => errors.push(message),
    onError: noop,
    onSuccess: noop
  })();

  handlers.get('AuthStateChanged')({
    sessionId: 'A',
    authState: 'NotAuthenticated',
    loginAttempt: 3
  });

  // The server's run card is the one notice; the dialog keeps its own sentence.
  assert.deepEqual(popups, []);
  assert.deepEqual(errors, ['prefill.auth.signInRefused']);
});

test('all service handlers route keyed progress and terminals without clearing sibling legacy state', async () => {
  const { getEventName, registerPrefillEventHandlers } = await loadEventHandlers();
  for (const serviceId of ['steam', 'epic', 'xbox', 'battlenet', 'riot']) {
    const handlers = new Map();
    const routed = [];
    let refreshes = 0;
    const connection = {
      on: (name, fn) => handlers.set(name, fn),
      onreconnecting: () => undefined,
      onreconnected: () => undefined
    };
    registerPrefillEventHandlers(connection, {
      serviceId,
      sessionRef: { current: { id: 'session' } },
      applyRunProgress: (event) => routed.push(event),
      rehydratePrefillProgress: async () => {
        refreshes++;
      },
      setIsPrefillActive: () => {
        throw new Error('Sibling activity cleared');
      },
      setPrefillProgress: () => {
        throw new Error('Sibling progress cleared');
      }
    });
    const onProgress = handlers.get(getEventName('PrefillProgress', serviceId));
    onProgress({ sessionId: 'session', progress: progress('1', 3) });
    onProgress({ sessionId: 'another', progress: progress('2', 4) });
    assert.deepEqual(
      routed.map((event) => event.operationId),
      ['1']
    );
    handlers.get(getEventName('PrefillStateChanged', serviceId))({
      sessionId: 'session',
      operationId: '1',
      daemonInstanceId: 'daemon',
      state: 'completed'
    });
    assert.equal(refreshes, 1);
  }
});

test('a run list fetched from the server drops the finished runs it no longer lists, and a push keeps them', async () => {
  const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const sessionRef = { current: { id: 'session' } };
  const runsRef = { current: [] };
  const shown = [];
  const updateRuns = bindLifted(
    liftHookCallback(hookPath, 'useCallback', 'pendingProgressRef.current.values()'),
    {
      sessionRef,
      runsRef,
      mergePrefillRuns,
      applyPrefillRunProgress,
      pendingProgressRef: { current: new Map() },
      setRuns: (next) => shown.push(next.map((entry) => entry.runId))
    }
  );
  const refetch = bindLifted(liftHookCallback(hookPath, 'useCallback', "'GetPrefillRuns'"), {
    supportsConcurrentPrefill: () => true,
    sessionRef,
    runsRef,
    runsRequestRef: { current: new Map() },
    runsAgainRef: { current: new Set() },
    updateRuns,
    dropUnlistedFinishedRuns,
    isPrefillRunActive,
    getErrorMessage: (error) => error.message,
    expectedAppCountRef: { current: 0 },
    setIsPrefillActive: () => undefined,
    setPrefillProgress: () => undefined
  });
  const answering = (listed) => ({ invoke: async () => listed });

  // A reset deleted finished run 1; the server now lists only the running run 2.
  runsRef.current = [run('1', 5, 'failed'), run('2', 3)];
  await refetch(answering([run('2', 4)]), 'session');
  assert.deepEqual(shown.at(-1), ['2']);

  // A running run the list leaves out stays, as before.
  runsRef.current = [run('1', 5, 'completed'), run('2', 3)];
  await refetch(answering([]), 'session');
  assert.deepEqual(shown.at(-1), ['2']);

  // A finished run the list still holds stays.
  runsRef.current = [run('1', 5, 'completed')];
  await refetch(answering([run('1', 5, 'completed')]), 'session');
  assert.deepEqual(shown.at(-1), ['1']);

  // A push names one run, so it never drops the others.
  runsRef.current = [run('1', 5, 'completed')];
  updateRuns([run('2', 1)]);
  assert.deepEqual(shown.at(-1), ['1', '2']);
});

test('a session update after a reset drops the finished runs the server no longer lists', async () => {
  const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const { getEventName, registerPrefillEventHandlers } = await loadEventHandlers();
  const sessionRef = { current: { id: 'session', expiresAt: '2026-09-12T11:00:00Z', runs: [] } };
  const runsRef = { current: [run('1', 5, 'failed')] };
  const shown = [];
  const updateRuns = bindLifted(
    liftHookCallback(hookPath, 'useCallback', 'pendingProgressRef.current.values()'),
    {
      sessionRef,
      runsRef,
      mergePrefillRuns,
      applyPrefillRunProgress,
      pendingProgressRef: { current: new Map() },
      setRuns: (next) => shown.push(next.map((entry) => entry.runId))
    }
  );
  const refetch = bindLifted(liftHookCallback(hookPath, 'useCallback', "'GetPrefillRuns'"), {
    supportsConcurrentPrefill: () => true,
    sessionRef,
    runsRef,
    runsRequestRef: { current: new Map() },
    runsAgainRef: { current: new Set() },
    updateRuns,
    dropUnlistedFinishedRuns,
    isPrefillRunActive,
    getErrorMessage: (error) => error.message,
    expectedAppCountRef: { current: 0 },
    setIsPrefillActive: () => undefined,
    setPrefillProgress: () => undefined
  });
  const sessionEffect = liftHookCallback(hookPath, 'useEffect', 'updateRuns(session.runs)');
  const handlers = new Map();
  const requests = [];
  registerPrefillEventHandlers(
    {
      on: (name, fn) => handlers.set(name, fn),
      onreconnecting: () => undefined,
      onreconnected: () => undefined,
      invoke: async () => []
    },
    {
      serviceId: 'steam',
      sessionRef,
      setSession: (update) => {
        sessionRef.current = update(sessionRef.current);
        bindLifted(sessionEffect, { session: sessionRef.current, updateRuns })();
      },
      setTimeRemaining: () => undefined,
      rehydratePrefillProgress: (connection, sessionId) => {
        const request = refetch(connection, sessionId);
        requests.push(request);
        return request;
      }
    }
  );

  // A reset deleted the idle container's failed run 1; its session update lists no runs.
  handlers.get(getEventName('DaemonSessionUpdated', 'steam'))({
    id: 'session',
    expiresAt: '2026-09-12T11:00:00Z',
    features,
    runs: []
  });
  await Promise.all(requests);
  assert.deepEqual(shown.at(-1), []);

  // Another session's update asks nothing of this tab.
  handlers.get(getEventName('DaemonSessionUpdated', 'steam'))({
    id: 'another',
    expiresAt: '2026-09-12T11:00:00Z',
    runs: []
  });
  assert.equal(requests.length, 1);
});

test("a run-list read for the new session is not merged into the old session's read", async () => {
  const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const sessionRef = { current: { id: 'A' } };
  const runsRef = { current: [] };
  const shown = [];
  const updateRuns = bindLifted(
    liftHookCallback(hookPath, 'useCallback', 'pendingProgressRef.current.values()'),
    {
      sessionRef,
      runsRef,
      mergePrefillRuns,
      applyPrefillRunProgress,
      pendingProgressRef: { current: new Map() },
      setRuns: (next) => shown.push(next.map((entry) => entry.runId))
    }
  );
  const refetch = bindLifted(liftHookCallback(hookPath, 'useCallback', "'GetPrefillRuns'"), {
    supportsConcurrentPrefill: () => true,
    sessionRef,
    runsRef,
    runsRequestRef: { current: new Map() },
    runsAgainRef: { current: new Set() },
    updateRuns,
    dropUnlistedFinishedRuns,
    isPrefillRunActive,
    getErrorMessage: (error) => error.message,
    expectedAppCountRef: { current: 0 },
    setIsPrefillActive: () => undefined,
    setPrefillProgress: () => undefined
  });
  const asked = [];
  let answerA;
  const connection = {
    invoke: (method, sessionId) => {
      asked.push(sessionId);
      if (sessionId === 'A') return new Promise((resolve) => (answerA = resolve));
      return Promise.resolve([{ ...run('9'), sessionId: 'B' }]);
    }
  };

  // Session A's read is still in flight when the page moves to session B and reads B's runs.
  const readA = refetch(connection, 'A');
  sessionRef.current = { id: 'B' };
  const readB = refetch(connection, 'B');
  answerA([]);
  await Promise.all([readA, readB]);

  assert.ok(asked.includes('B'), `asked ${asked.join(',')}`);
  assert.deepEqual(shown.at(-1), ['9']);
});

test('a newer progress clears the reconnecting mark and offers Start again; a replay of the same step keeps it', () => {
  const marked = [{ ...run('1', 4), recovering: true }];
  assert.equal(canStartPrefill({ features, runs: marked, maxConcurrentRuns: 4 }), false);

  // The subscribe replay repeats the progress the listed snapshot already holds.
  const replayed = applyPrefillRunProgress(marked, progress('1', 4));
  assert.equal(replayed[0], marked[0]);
  assert.equal(getPrefillRunProgress(replayed[0]).state, 'reconnecting');

  const next = applyPrefillRunProgress(marked, progress('1', 5));
  assert.equal(next[0].recovering, false);
  assert.equal(getPrefillRunProgress(next[0]).state, 'downloading');
  assert.equal(getPrefillRunProgress(next[0]).bytesPerSecond, 10);
  assert.equal(canStartPrefill({ features, runs: next, maxConcurrentRuns: 4 }), true);
});
