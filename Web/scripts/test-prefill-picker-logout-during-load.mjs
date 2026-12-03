import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';

const LIBRARY = [
  { appId: '10', name: 'Portal 2' },
  { appId: '20', name: 'Half-Life 2' }
];

const abortableHold = (signal) => {
  const gate = deferred();
  const rejectAborted = () => gate.reject(new DOMException('aborted', 'AbortError'));
  if (signal?.aborted) {
    rejectAborted();
  } else {
    signal?.addEventListener('abort', rejectAborted, { once: true });
  }
  return gate;
};

test('logout while the first game-picker load waits for cached ids or cache status never leaves an open empty picker', async () => {
  for (const waitStage of ['cached-ids', 'cache-status']) {
    let stageEntered = deferred();
    const panel = await mountPanel({
      signalR: {
        session: {
          id: 'session-1',
          status: 'Active',
          expiresAt: new Date(Date.now() + 3600000).toISOString(),
          loginAttempt: null,
          maxConcurrentRuns: 1
        },
        hubConnection: { current: { invoke: async () => undefined } }
      },
      fetch: async (url) => {
        if (String(url).endsWith('/games')) {
          return { ok: true, json: async () => LIBRARY };
        }
        return { ok: true, json: async () => ({}) };
      },
      api: {
        getPrefillCachedApps: (_serviceId, signal) => {
          if (waitStage === 'cached-ids') {
            stageEntered.resolve();
            return abortableHold(signal).promise;
          }
          return Promise.resolve([{ appId: '10' }]);
        },
        getPrefillCacheStatus: (_sessionId, _appIds, _basePath, _os, signal) => {
          stageEntered.resolve();
          return abortableHold(signal).promise;
        }
      }
    });

    try {
      const opening = panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
      await stageEntered.promise;
      await panel.settle();

      const loadingModal = panel.propsOf('GameSelectionModal');
      assert.equal(loadingModal.opened, true, `${waitStage}: picker should be open while loading`);
      assert.equal(loadingModal.isLoading, true, `${waitStage}: picker should still be loading`);
      assert.deepEqual(loadingModal.games, [], `${waitStage}: first load starts with no rows`);

      panel.signalR.isLoggedIn = false;
      await panel.settle();
      await opening;
      await panel.settle();

      const settledModal = panel.propsOf('GameSelectionModal');
      if (settledModal.opened) {
        assert.deepEqual(
          settledModal.games.map((game) => game.appId),
          LIBRARY.map((game) => game.appId),
          `${waitStage}: an open picker after logout during first load must not show an empty library`
        );
        assert.equal(
          settledModal.isLoading,
          false,
          `${waitStage}: loading indicator should stop after logout`
        );
        assert.deepEqual(
          settledModal.outdatedAppIds,
          [],
          `${waitStage}: outdated badges should clear after logout`
        );
        for (const cachedId of settledModal.cachedAppIds) {
          assert.ok(
            settledModal.unknownAppIds.includes(cachedId),
            `${waitStage}: cached app ${cachedId} must be marked unknown after logout`
          );
        }
      }
    } finally {
      panel.unmount();
    }
  }
});
