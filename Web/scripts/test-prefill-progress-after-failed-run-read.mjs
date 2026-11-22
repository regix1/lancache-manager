import assert from 'node:assert/strict';
import test from 'node:test';
import { mountPage, sessionNamed } from './prefill-page.mjs';
import { compileToUrl } from './transpile-module.mjs';

// One failed read of the run list marks the running prefill as reconnecting. The connection is fine and
// the daemon keeps sending progress, so the next progress event for that run must show it downloading at
// the event's speed again, not "Reconnecting" at 0 for the rest of the run. The shipped Prefill page hook
// runs here on a hook store against a stand-in hub: it adopts a running session, its run-list read is held
// until the test fails it, and then the hub delivers a progress event.

const { getPrefillRunProgress } = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);

const RUN_ID = 'run-1';
const SESSION_ID = 'session';

const runningRun = () => ({
  runId: RUN_ID,
  sessionId: SESSION_ID,
  daemonInstanceId: 'daemon',
  options: {
    appIds: ['10'],
    selection: 'selected',
    operatingSystems: ['windows'],
    force: false,
    maxConcurrency: 4
  },
  snapshot: {
    operationId: RUN_ID,
    daemonInstanceId: 'daemon',
    sequence: 1,
    startedAt: '2026-09-12T10:00:00Z',
    updatedAt: '2026-09-12T10:01:00Z',
    state: 'downloading',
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

const runningSession = () => ({
  ...sessionNamed(SESSION_ID, 'Active'),
  userId: 'admin',
  createdAt: '2026-09-12T09:00:00Z',
  authState: 'Authenticated',
  loginAttempt: 1,
  daemonInstanceId: 'daemon',
  features: [
    'concurrentPrefill',
    'operationProgress',
    'targetedCancel',
    'inlineSelection',
    'activeOperations'
  ],
  maxConcurrentRuns: 3,
  runs: [runningRun()]
});

/**
 * A hub that is always connected: it lists one running session, accepts the subscribe, and holds every
 * run-list read until the test answers it. The handlers the hook registers are kept by event name.
 */
const standInHub = () => {
  const handlers = new Map();
  const runReads = [];
  return {
    state: 'Connected',
    handlers,
    runReads,
    on: (event, handler) => handlers.set(event, handler),
    onreconnecting: () => undefined,
    onreconnected: () => undefined,
    onclose: () => undefined,
    start: async () => undefined,
    stop: async () => undefined,
    invoke: (method) => {
      if (method === 'GetMySessions') return Promise.resolve([runningSession()]);
      if (method === 'GetPrefillRuns')
        return new Promise((resolve, reject) => runReads.push({ resolve, reject }));
      return Promise.resolve(undefined);
    }
  };
};

test('a progress event after a failed run-list read shows the run downloading again', async () => {
  const hub = standInHub();
  // The page adopts the running session and reads its run list; that read fails once (a slow reply or a
  // server error).
  const page = await mountPage({ build: () => hub });
  const shownRun = () => getPrefillRunProgress(page.shown.runs.find((run) => run.runId === RUN_ID));
  assert.equal(
    hub.runReads.length,
    1,
    'the page never read the run list, so the test proves nothing'
  );
  hub.runReads[0].reject(new Error('The run list read timed out.'));
  await page.settle();
  assert.equal(
    shownRun().state,
    'reconnecting',
    'the failed read did not mark the run, so the test proves nothing'
  );

  // The daemon keeps downloading and its next progress event arrives over the working connection.
  hub.handlers.get('PrefillProgress')({
    sessionId: SESSION_ID,
    progress: {
      operationId: RUN_ID,
      daemonInstanceId: 'daemon',
      sequence: 2,
      state: 'downloading',
      currentAppId: '10',
      currentAppName: 'Game 10',
      bytesDownloaded: 23,
      totalBytes: 100,
      totalBytesTransferred: 123,
      percentComplete: 23,
      bytesPerSecond: 10,
      elapsedSeconds: 3,
      updatedAt: '2026-09-12T10:01:05Z',
      totalApps: 3
    }
  });
  await page.settle();

  const shown = shownRun();
  assert.deepEqual(
    { state: shown.state, bytesPerSecond: shown.bytesPerSecond },
    { state: 'downloading', bytesPerSecond: 10 },
    `after a new progress event the run still shows "${shown.state}" at ${shown.bytesPerSecond} bytes per second`
  );
});
