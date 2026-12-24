import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftHookCallback, make } from './transpile-module.mjs';

/** A Session History page past the end of a list that shrank moves to the last page by itself. */

const SESSIONS = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
const PUSH_ORDER = 'src/components/features/prefill/hooks/sessionPushOrder.ts';
const pushOrder = Object.fromEntries(
  ['snapshotSessionPushes', 'pushedSessionsSince', 'overlayPushedSessions'].map((name) => [
    name,
    make(PUSH_ORDER, name, {})
  ])
);
const loaderSource = liftHookCallback(SESSIONS, 'useCallback', 'setHasLoadedSessions');

for (const { totalCount, lastPage } of [
  { totalCount: 21, lastPage: 2 },
  { totalCount: 0, lastPage: 1 }
]) {
  test(`page 3 of a history that shrank to ${totalCount} rows reads page ${lastPage}`, async () => {
    const state = { page: 3, sessions: [{ sessionId: 'shown' }], loading: false };
    const asked = [];
    const sessionsRequestRef = { current: 0 };
    const rows = totalCount === 0 ? [] : [{ sessionId: 'last' }];
    const load = () =>
      bindLifted(
        loaderSource,
        {
          mockMode: false,
          page: state.page,
          pageSize: 20,
          statusFilter: '',
          platformFilter: 'all',
          sessionsRequestRef,
          sessionPushesRef: { current: new Map() },
          newestHistoryReadRef: { current: new Map() },
          ...pushOrder,
          ApiService: {
            getPrefillSessions: async (page) => {
              asked.push(page);
              return { sessions: page === lastPage ? rows : [], totalCount };
            },
            getActivePrefillSessions: async () => [],
            getPrefillSessionHistory: () => new Promise(() => undefined)
          },
          setPage: (value) => {
            state.page = value;
          },
          setSessions: (value) => {
            state.sessions = value;
          },
          setLoadingSessions: (value) => {
            state.loading = value;
          }
        },
        {},
        () => () => undefined
      )();

    await load();
    assert.equal(state.page, lastPage, 'the list stayed on a page past its end');
    assert.deepEqual(state.sessions, [{ sessionId: 'shown' }], 'the list was emptied on the way');
    assert.equal(state.loading, true, 'the loading mark ended before the last page was read');

    // The component's effect runs the loader again, because the page is one of its dependencies.
    await load();
    assert.deepEqual(asked, [3, lastPage]);
    assert.deepEqual(state.sessions, rows);
    assert.equal(state.loading, false);
  });
}
