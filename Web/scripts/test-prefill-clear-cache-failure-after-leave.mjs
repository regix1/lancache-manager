import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';

/**
 * When "Clear all cached" fails after the person leaves the Prefill page or loses the session,
 * the failure must still raise an error notification instead of disappearing silently.
 */
test('failed clear-all cache still notifies the user after leaving the page or losing the session', async () => {
  const cases = [
    {
      name: 'leaving the page',
      leave: async (panel) => {
        panel.unmount();
      }
    },
    {
      name: 'losing the session',
      leave: async (panel) => {
        panel.signalR.session = null;
        await panel.settle();
      }
    }
  ];

  const failures = [];
  for (const scenario of cases) {
    const clearCall = deferred();
    const panel = await mountPanel({
      api: { clearAllPrefillCache: () => clearCall.promise }
    });
    let unmounted = false;
    try {
      const onClearAllCache = panel.propsOf('GameSelectionModal').onClearAllCache;
      assert.equal(typeof onClearAllCache, 'function', 'admin panel must pass onClearAllCache');

      const pending = onClearAllCache();
      await scenario.leave(panel);
      if (scenario.name === 'leaving the page') unmounted = true;

      clearCall.reject(new Error('clear failed'));
      await pending;
      await turns(4);

      if (!panel.notified.includes('prefill.errors.clearAllFromCacheFailed')) {
        failures.push(
          `${scenario.name}: expected error notification prefill.errors.clearAllFromCacheFailed, got ${JSON.stringify(panel.notified)}`
        );
      }
      if (panel.logs.some((entry) => entry.message === 'prefill.log.clearedAllFromCache')) {
        failures.push(`${scenario.name}: failed clear logged clearedAllFromCache`);
      }
    } finally {
      if (!unmounted) panel.unmount();
    }
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});
