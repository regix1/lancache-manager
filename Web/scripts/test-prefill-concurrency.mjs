import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, bindLifted, liftHookCallback, liftConstArrow } from './transpile-module.mjs';
import { moduleUrl } from './transpile-module.mjs';
import { failedAttempt, isTimeoutError } from './failure-attempt.mjs';
import { runningRun, runningSession, signInPushes, signInStore } from './prefill-page.mjs';
import { containerListWait } from './scheduled-containers.mjs';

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
const { features } = runningSession();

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
const run = (id, sequence = 1, state = 'downloading') => {
  const base = runningRun();
  return {
    ...base,
    runId: id,
    sessionId: 'session',
    options: { ...base.options, appIds: [id] },
    snapshot: {
      ...base.snapshot,
      operationId: id,
      sequence,
      startedAt: `2026-09-12T10:00:0${id}Z`,
      state
    }
  };
};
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
      'ApiService.cancelPrefillRun'
    ),
    {
      ApiService: {
        cancelPrefillRun: async (...args) => {
          calls.push(args);
          await pending;
        }
      },
      serviceBasePath: 'steam-daemon',
      sessionRef: { current: { id: 'session' } },
      runsRef,
      cancelRunsRef,
      unansweredCancelsRef: { current: new Set() },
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
  assert.deepEqual(calls, [['session', '1', 'steam-daemon']]);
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
      unansweredCancelsRef: { current: new Set() },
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
      waitForContainerList: containerListWait(),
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
      unansweredCancelsRef: { current: new Set() },
      isTimeoutError,
      isPrefillRunActive,
      setCancelingRunIds: () => undefined,
      setRunErrors: (update) => {
        runErrors = update(runErrors);
      },
      setPersistentContainers: (update) => update([container]),
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message,
      failedAttempt,
      ApiService: {
        cancelPersistentPrefill: () =>
          new Promise((resolve, reject) => {
            release = () => (fail ? reject(new Error('refused')) : resolve());
          })
      },
      waitForContainerList: containerListWait(),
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
      'ApiService.cancelPrefillRun'
    ),
    {
      ApiService: { cancelPrefillRun: async () => pending },
      serviceBasePath: 'steam-daemon',
      sessionRef: { current: { id: 'session' } },
      runsRef,
      cancelRunsRef: { current: new Set() },
      unansweredCancelsRef: { current: new Set() },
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
      '../persistentPrefillConstants': await compileToUrl(
        '../src/components/features/prefill/persistentPrefillConstants.ts'
      ),
      '@components/features/management/schedules/scheduled-prefill/usePersistentLoginChallengeSignalR':
        signInPushes,
      '@components/features/management/schedules/scheduled-prefill/persistentLoginStore':
        signInStore,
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
  onAuthState({ sessionId: 'B', authState: 'LoggingIn' });
  assert.deepEqual(states, []);

  onAuthState({ sessionId: 'A', authState: 'Authenticated' });
  assert.deepEqual(states, ['Authenticated']);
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

const PREFILL_HOOK = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';

/**
 * The run list of the Prefill page: `updateRuns` and `refetch`, the shipped merge and the shipped
 * read, on `sessionRef` and `runsRef`. `listed` answers the read of a session id, and `shown` gets
 * the ids of the runs each write puts on the page.
 */
const runList = (listed, sessionRef, runsRef = { current: [] }) => {
  const shown = [];
  const updateRuns = bindLifted(
    liftHookCallback(PREFILL_HOOK, 'useCallback', 'pendingProgressRef.current.values()'),
    {
      sessionRef,
      runsRef,
      mergePrefillRuns,
      applyPrefillRunProgress,
      pendingProgressRef: { current: new Map() },
      setRuns: (next) => shown.push(next.map((entry) => entry.runId))
    }
  );
  const refetch = bindLifted(
    liftHookCallback(PREFILL_HOOK, 'useCallback', 'runsRequestRef.current.get'),
    {
      API_BASE: '/api',
      serviceBasePath: 'steam-daemon',
      fetch: async (url, options) => listed(url.split('/').at(-2), options),
      ApiService: {
        getFetchOptions: (options) => options,
        handleResponse: async (answer) => answer
      },
      supportsConcurrentPrefill: () => true,
      sessionRef,
      runsRef,
      runsRequestRef: { current: new Map() },
      runsAgainRef: { current: new Set() },
      updateRuns,
      clearSettledCancels: () => undefined,
      dropUnlistedFinishedRuns,
      isPrefillRunActive,
      getErrorMessage: (error) => error.message
    }
  );
  return { runsRef, shown, updateRuns, refetch };
};

test('a run list fetched from the server drops the finished runs it no longer lists, and a push keeps them', async () => {
  const sessionRef = { current: { id: 'session' } };
  let listed = [];
  const { runsRef, shown, updateRuns, refetch } = runList(() => listed, sessionRef);

  // A reset deleted finished run 1; the server now lists only the running run 2.
  runsRef.current = [run('1', 5, 'failed'), run('2', 3)];
  listed = [run('2', 4)];
  await refetch('session');
  assert.deepEqual(shown.at(-1), ['2']);

  // A running run the list leaves out stays, as before.
  runsRef.current = [run('1', 5, 'completed'), run('2', 3)];
  listed = [];
  await refetch('session');
  assert.deepEqual(shown.at(-1), ['2']);

  // A finished run the list still holds stays.
  runsRef.current = [run('1', 5, 'completed')];
  listed = [run('1', 5, 'completed')];
  await refetch('session');
  assert.deepEqual(shown.at(-1), ['1']);

  // A push names one run, so it never drops the others.
  runsRef.current = [run('1', 5, 'completed')];
  updateRuns([run('2', 1)]);
  assert.deepEqual(shown.at(-1), ['1', '2']);
});

test('a session update after a reset drops the finished runs the server no longer lists', async () => {
  const { getEventName, registerPrefillEventHandlers } = await loadEventHandlers();
  const sessionRef = { current: { id: 'session', expiresAt: '2026-09-12T11:00:00Z', runs: [] } };
  const { shown, updateRuns, refetch } = runList(() => [], sessionRef, {
    current: [run('1', 5, 'failed')]
  });
  const sessionEffect = liftHookCallback(PREFILL_HOOK, 'useEffect', 'updateRuns(session.runs)');
  const handlers = new Map();
  const requests = [];
  registerPrefillEventHandlers(
    {
      on: (name, fn) => handlers.set(name, fn),
      onreconnecting: () => undefined,
      onreconnected: () => undefined
    },
    {
      serviceId: 'steam',
      sessionRef,
      setSession: (update) => {
        sessionRef.current = update(sessionRef.current);
        bindLifted(sessionEffect, {
          session: sessionRef.current,
          clearSettledCancels: () => undefined,
          updateRuns
        })();
      },
      setTimeRemaining: () => undefined,
      rehydratePrefillProgress: (sessionId) => {
        const request = refetch(sessionId);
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
  const sessionRef = { current: { id: 'A' } };
  const asked = [];
  let answerA;
  const answerRuns = (sessionId) => {
    asked.push(sessionId);
    if (sessionId === 'A') return new Promise((resolve) => (answerA = resolve));
    return [{ ...run('9'), sessionId: 'B' }];
  };
  const { shown, refetch } = runList(answerRuns, sessionRef);

  // Session A's read is still in flight when the page moves to session B and reads B's runs.
  const readA = refetch('A');
  sessionRef.current = { id: 'B' };
  const readB = refetch('B');
  answerA([]);
  await Promise.all([readA, readB]);

  assert.ok(asked.includes('B'), `asked ${asked.join(',')}`);
  assert.deepEqual(shown.at(-1), ['9']);
});

test('a run-list read ends after 30 s and lets a read that joined it run', async (t) => {
  const timeouts = [];
  const controller = new AbortController();
  t.mock.method(AbortSignal, 'timeout', (ms) => {
    timeouts.push(ms);
    return controller.signal;
  });
  let reads = 0;
  const answerRuns = (_sessionId, options) => {
    reads += 1;
    if (reads === 1) {
      return new Promise((_resolve, reject) => {
        options.signal.addEventListener('abort', () => reject(options.signal.reason), {
          once: true
        });
      });
    }
    return [run('2', 4)];
  };
  const { shown, refetch } = runList(answerRuns, { current: { id: 'session' } });

  const first = refetch('session');
  assert.deepEqual(timeouts, [30000]);
  const second = refetch('session');
  controller.abort(new DOMException('timed out', 'TimeoutError'));
  await Promise.all([first, second]);

  assert.equal(reads, 2);
  assert.deepEqual(shown.at(-1), ['2']);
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
