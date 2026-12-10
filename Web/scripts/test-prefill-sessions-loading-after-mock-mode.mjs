import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftHookCallback, make } from './transpile-module.mjs';

const pushOrder = {
  snapshotSessionPushes: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'snapshotSessionPushes',
    {}
  ),
  pushedSessionsSince: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'pushedSessionsSince',
    {}
  ),
  overlayPushedSessions: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'overlayPushedSessions',
    {}
  )
};

/**
 * Mock mode empties the Prefill Sessions list, since no prefill container stands behind it. Turning
 * mock mode off reads the real list from nothing, so the section shows its loading rows until the
 * read lands, as on the first visit, rather than "no active sessions" over a list it has not read.
 * The shipped session loader runs against reads the test holds open; the section draws its loading
 * rows while `loadingSessions && !hasLoadedSessions`.
 */

const SESSIONS = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
const loaderSource = liftHookCallback(SESSIONS, 'useCallback', 'setHasLoadedSessions');

test('turning mock mode off shows the loading rows until the real sessions land', async () => {
  const state = { loadingSessions: true, hasLoadedSessions: false };
  const reads = [];
  const read = () =>
    new Promise((resolve) => {
      reads.push(resolve);
    });
  const sessionsRequestRef = { current: 0 };
  const loaderFor = (mockMode) =>
    bindLifted(
      loaderSource,
      {
        mockMode,
        sessionsRequestRef,
        sessionPushesRef: { current: new Map() },
        ...pushOrder,
        page: 1,
        pageSize: 20,
        statusFilter: '',
        platformFilter: 'all',
        ApiService: {
          getPrefillSessions: read,
          getActivePrefillSessions: read,
          getPrefillSessionHistory: () => new Promise(() => undefined)
        },
        setLoadingSessions: (value) => {
          state.loadingSessions = value;
        },
        setHasLoadedSessions: (value) => {
          state.hasLoadedSessions = value;
        }
      },
      {},
      () => () => undefined
    );
  const showsLoadingRows = () => state.loadingSessions && !state.hasLoadedSessions;
  /** Answers the two reads one load sends: no listed sessions and no active ones. */
  const answerLoad = async () => {
    const [listed, active] = reads.splice(0, 2);
    listed({ sessions: [], totalCount: 0 });
    active([]);
    for (let step = 0; step < 4; step += 1) await new Promise((resolve) => setImmediate(resolve));
  };

  const firstLoad = loaderFor(false)();
  assert.ok(showsLoadingRows(), 'the first read does not show the loading rows');
  await answerLoad();
  await firstLoad;
  assert.equal(showsLoadingRows(), false);

  await loaderFor(true)();
  assert.equal(showsLoadingRows(), false, 'mock mode shows loading rows with nothing to load');

  // Mock mode turned off; the read of the real list is held.
  const liveLoad = loaderFor(false)();
  assert.equal(reads.length, 2, 'leaving mock mode did not read the sessions');
  assert.ok(
    showsLoadingRows(),
    'after leaving mock mode the section drew the empty list instead of its loading rows while the real read was out'
  );
  await answerLoad();
  await liveLoad;
  assert.equal(showsLoadingRows(), false);
});
