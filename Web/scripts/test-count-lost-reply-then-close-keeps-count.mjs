import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { ApiError, createDialogHarness, namedGame, noop } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { loadApi } from './transpile-module.mjs';

/**
 * A lost 204 reply to Count in background while the dialog is still open must retry once before
 * clearing the backgrounded mark, so closing afterward does not cancel a count the server kept.
 * A second dialog opened while the first dialog's background request is in flight must not show
 * busy or ignore clicks for its own count.
 */

const DIALOGS = ['game', 'service'];

const NEXT_ROW = {
  game: { ...namedGame, game_name: 'League of Legends' },
  service: { service_name: 'blizzard', cache_files_found: 3, total_size_bytes: 300 }
};

const NETWORK_DROPS = [
  [
    'networkApiError',
    () => new ApiError({ status: 0, kind: 'network', message: 'Failed to fetch' })
  ],
  ['fetchTypeError', () => new TypeError('Failed to fetch')]
];

const targetOf = (harness, dialog) =>
  dialog === 'service' ? harness.state.service : harness.state.game;

test('a lost 204 reply to Count in background while the dialog is open retries once and keeps the count running when closed', async () => {
  for (const dialog of DIALOGS) {
    for (const [dropName, buildDrop] of NETWORK_DROPS) {
      // Lost 204 while open: first POST drops, immediate retry answers 204, dialog closes without canceling.
      const firstPost = deferred();
      const stops = [];
      const cancels = [];
      let bgCalls = 0;
      const start = () =>
        Promise.resolve({ operationId: `count-${dialog}-${dropName}`, status: 'running' });
      const api = {
        startNamedGameCacheFileCount: start,
        startServiceCacheFileCount: start,
        getCacheFileCountStatus: (operationId) =>
          Promise.resolve({
            operationId,
            isProcessing: true,
            stageKey:
              dialog === 'service'
                ? 'signalr.serviceRemove.cache.sweeping'
                : 'signalr.gameRemove.cache.sweeping'
          }),
        keepCacheFileCountInBackground: () => {
          bgCalls += 1;
          return bgCalls === 1 ? firstPost.promise : Promise.resolve();
        },
        stopCacheFileCount: (operationId) => {
          stops.push(operationId);
          return Promise.resolve();
        },
        cancelOperation: (operationId) => {
          cancels.push(operationId);
          return Promise.resolve();
        }
      };

      const harness = createDialogHarness(api, { dialog });
      const cleanup = harness.open();
      try {
        await turn();
        await turn();

        const click = harness.clickBackground();
        firstPost.reject(buildDrop());
        await click;
        // Close cleanup runs after the dialog closes (either from the retry's 204 or user close).
        cleanup();
        await turn();

        assert.equal(
          bgCalls,
          2,
          `${dialog} (${dropName}): open-dialog network drop must retry once`
        );
        assert.equal(
          targetOf(harness, dialog).value,
          null,
          `${dialog} (${dropName}): dialog must close once the retry succeeds`
        );
        assert.equal(
          harness.modalProps().error,
          null,
          `${dialog} (${dropName}): successful retry must show no error`
        );
        assert.deepEqual(
          stops,
          [],
          `${dialog} (${dropName}): closing after a lost 204 retry succeeds must not stop the count`
        );
        assert.deepEqual(
          cancels,
          [],
          `${dialog} (${dropName}): closing after a lost 204 retry succeeds must not call cancelOperation`
        );
      } finally {
        cleanup();
      }
    }

    // Confirmed failure (both initial POST and retry fail): dialog stays open with error and closing calls stop, not cancelOperation.
    {
      const firstPost = deferred();
      const stops = [];
      const cancels = [];
      let bgCalls = 0;
      const start = () =>
        Promise.resolve({ operationId: `count-${dialog}-double-fail`, status: 'running' });
      const api = {
        startNamedGameCacheFileCount: start,
        startServiceCacheFileCount: start,
        getCacheFileCountStatus: (operationId) =>
          Promise.resolve({
            operationId,
            isProcessing: true,
            stageKey:
              dialog === 'service'
                ? 'signalr.serviceRemove.cache.sweeping'
                : 'signalr.gameRemove.cache.sweeping'
          }),
        keepCacheFileCountInBackground: () => {
          bgCalls += 1;
          return bgCalls === 1
            ? firstPost.promise
            : Promise.reject(
                new ApiError({ status: 0, kind: 'network', message: 'Failed to fetch' })
              );
        },
        stopCacheFileCount: (operationId) => {
          stops.push(operationId);
          return Promise.resolve();
        },
        cancelOperation: (operationId) => {
          cancels.push(operationId);
          return Promise.resolve();
        }
      };

      const harness = createDialogHarness(api, { dialog });
      const cleanup = harness.open();
      let closed = false;
      try {
        await turn();
        await turn();

        const click = harness.clickBackground();
        firstPost.reject(new ApiError({ status: 0, kind: 'network', message: 'Failed to fetch' }));
        await click;

        assert.equal(bgCalls, 2, `${dialog}: network drop retries once before failing`);
        assert.notEqual(
          targetOf(harness, dialog).value,
          null,
          `${dialog}: confirmed failure keeps the dialog open`
        );
        assert.equal(harness.modalProps().error?.text, 'common.errors.requestFailed');

        cleanup();
        closed = true;
        await turn();
        assert.deepEqual(
          stops,
          [`count-${dialog}-double-fail`],
          `${dialog}: closing after double network drop must call stopCacheFileCount`
        );
        assert.deepEqual(
          cancels,
          [],
          `${dialog}: closing after double network drop must not call cancelOperation`
        );
      } finally {
        if (!closed) cleanup();
      }
    }

    // HTTP 500 while open does not retry, keeps dialog open with error, and calls stop on close.
    {
      const firstPost = deferred();
      const stops = [];
      const cancels = [];
      let bgCalls = 0;
      const start = () =>
        Promise.resolve({ operationId: `count-${dialog}-500`, status: 'running' });
      const api = {
        startNamedGameCacheFileCount: start,
        startServiceCacheFileCount: start,
        getCacheFileCountStatus: (operationId) =>
          Promise.resolve({
            operationId,
            isProcessing: true,
            stageKey:
              dialog === 'service'
                ? 'signalr.serviceRemove.cache.sweeping'
                : 'signalr.gameRemove.cache.sweeping'
          }),
        keepCacheFileCountInBackground: () => {
          bgCalls += 1;
          return firstPost.promise;
        },
        stopCacheFileCount: (operationId) => {
          stops.push(operationId);
          return Promise.resolve();
        },
        cancelOperation: (operationId) => {
          cancels.push(operationId);
          return Promise.resolve();
        }
      };

      const harness = createDialogHarness(api, { dialog });
      const cleanup = harness.open();
      let closed = false;
      try {
        await turn();
        await turn();

        const click = harness.clickBackground();
        firstPost.reject(
          new ApiError({
            status: 500,
            kind: 'http',
            body: { error: 'Server error' },
            message: 'Server error'
          })
        );
        await click;

        assert.equal(bgCalls, 1, `${dialog}: HTTP 500 must not retry`);
        assert.equal(harness.modalProps().error?.text, 'Server error');

        cleanup();
        closed = true;
        await turn();
        assert.deepEqual(stops, [`count-${dialog}-500`]);
        assert.deepEqual(cancels, []);
      } finally {
        if (!closed) cleanup();
      }
    }
  }
});

test('a second dialog opened while the first dialog background POST is in flight is not busy and accepts its own click', async () => {
  for (const dialog of DIALOGS) {
    const postA = deferred();
    const postB = deferred();
    const backgroundCalls = [];
    let starts = 0;
    const start = () => {
      starts += 1;
      return Promise.resolve({ operationId: `count-${starts}`, status: 'running' });
    };
    const api = {
      startNamedGameCacheFileCount: start,
      startServiceCacheFileCount: start,
      getCacheFileCountStatus: (operationId) =>
        Promise.resolve({
          operationId,
          isProcessing: true,
          stageKey:
            dialog === 'service'
              ? 'signalr.serviceRemove.cache.sweeping'
              : 'signalr.gameRemove.cache.sweeping'
        }),
      keepCacheFileCountInBackground: (operationId) => {
        backgroundCalls.push(operationId);
        return operationId === 'count-1' ? postA.promise : postB.promise;
      },
      stopCacheFileCount: () => Promise.resolve(),
      cancelOperation: () => Promise.resolve()
    };

    const harness = createDialogHarness(api, { dialog });
    const cleanupA = harness.open();
    let cleanupB = noop;
    try {
      await turn();
      await turn();
      assert.equal(harness.state.backgroundableId.value, 'count-1');

      const clickA = harness.clickBackground();
      assert.equal(harness.modalProps().backgroundBusy, true, `${dialog} A must show busy`);
      assert.equal(harness.state.backgroundBusy.value, true, `${dialog} A state busy`);

      // Close A and open B while A's background POST is still pending.
      harness.modalProps().onClose();
      cleanupA();
      targetOf(harness, dialog).set(NEXT_ROW[dialog]);
      cleanupB = harness.open();
      await turn();
      await turn();
      assert.equal(harness.state.backgroundableId.value, 'count-2');

      // Dialog B reads the shipped backgroundBusy prop and must not show busy.
      assert.equal(
        harness.modalProps().backgroundBusy,
        false,
        `${dialog} B must not show busy while A's request is in flight`
      );
      assert.equal(harness.state.backgroundBusy.value, false, `${dialog} B state must not be busy`);
      const [secondaryB] = harness.renderFooterButtons();
      assert.doesNotMatch(
        secondaryB,
        /aria-disabled="true"/,
        `${dialog} B button must not be disabled`
      );
      assert.doesNotMatch(secondaryB, /<svg\b/, `${dialog} B button must not show spinner`);

      // Dialog B accepts its own Count in background click while A's request is still out.
      const clickB = harness.clickBackground();
      assert.deepEqual(
        backgroundCalls,
        ['count-1', 'count-2'],
        `${dialog} B click must not be ignored while A's POST is in flight`
      );
      assert.equal(harness.modalProps().backgroundBusy, true, `${dialog} B must now show busy`);

      // A's POST fails with HTTP 500 while B's POST is still in flight; B stays busy with no error.
      postA.reject(
        new ApiError({
          status: 500,
          kind: 'http',
          body: { error: 'Server error' },
          message: 'Server error'
        })
      );
      await clickA;
      assert.equal(
        harness.modalProps().backgroundBusy,
        true,
        `${dialog} B must stay busy after A's POST settles`
      );
      assert.equal(harness.modalProps().error, null, `${dialog} B must show no error from A`);

      // B's POST resolves; B closes and busy clears.
      postB.resolve();
      await clickB;
      assert.equal(targetOf(harness, dialog).value, null, `${dialog} B must close on 204`);
      assert.equal(harness.modalProps().backgroundBusy, false, `${dialog} B busy must clear`);
    } finally {
      cleanupA();
      cleanupB();
    }
  }
});

test('ApiService.stopCacheFileCount posts to the count stop route with a timeout signal', async () => {
  const api = await loadApi('stop-route-check');
  const requests = [];
  const originalFetch = globalThis.fetch;
  globalThis.fetch = (input, init) => {
    requests.push({ url: new URL(String(input), 'http://lancache.test'), init });
    return Promise.resolve(new Response(null, { status: 204 }));
  };
  try {
    await api.stopCacheFileCount('count/1');
  } finally {
    globalThis.fetch = originalFetch;
  }

  assert.equal(requests.length, 1);
  assert.equal(requests[0].url.pathname, '/api/cache/count/count%2F1/stop');
  assert.equal(requests[0].init?.method, 'POST');
  assert.ok(
    requests[0].init?.signal instanceof AbortSignal,
    'stopCacheFileCount must attach a timeout AbortSignal'
  );
});
