import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel, t } from './prefill-panel.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';
import { operationBusyFor, ordersOf } from './transpile-module.mjs';

/**
 * A click that retires the requests in flight (a scan start over a saved-scan read, a game picker
 * closed during "Clear all cached") must not leave the busy state of a retired request on screen:
 * once nothing is out, no spinner or busy flag stays behind for a request that no longer runs.
 */

const DETAIL_ROWS = [{ url: '/depot/1/chunk/a', missCount: 3 }];

const QUEUED_SCAN = {
  id: 'scan',
  type: 'corruption_detection',
  status: 'queued',
  details: { operationId: 'scan', detectionMethod: 'repeated_miss' }
};

test('the corruption card drops the details spinner of a service once a scan start retired its details read', async () => {
  const wrong = [];

  for (const order of ordersOf(['answerSavedRead', 'answerDetailsRead'])) {
    const { hooks, draw, unmount } = hookStore();
    const hub = eventHub();
    const noop = () => undefined;
    let runs = [];
    let page;
    const Manager = corruptionManagerOn(hooks, heldTimers(), {
      API_BASE: '/api',
      fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
      useSignalR: () => hub,
      useNotifications: () => ({ runs, addNotification: noop, isAnyRemovalRunning: false }),
      useOperationBusy: (options) => operationBusyFor(options, runs),
      useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
      ApiService: {
        getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
        getCorruptionDetails: (...args) => page.held('details')(...args),
        startCorruptionDetection: async () => ({ status: 'running' }),
        getFetchOptions: (options) => options ?? {}
      }
    });
    page = heldPage(
      () => draw(() => Manager({ authMode: 'authenticated', mockMode: false })),
      unmount
    );
    const shown = () => elementsIn(page.drawOnce(), () => undefined);
    const heldOf = (api) => page.reads.filter((read) => read.api === api);
    const steamExpander = (tree) =>
      tree.find(
        (element) =>
          element.props?.['aria-expanded'] !== undefined &&
          [
            t('management.corruption.expandDetails', { service: 'steam' }),
            t('management.corruption.collapseDetails', { service: 'steam' })
          ].includes(element.props['aria-label'])
      );

    try {
      await page.settle();
      await page.answer(heldOf('cached'), cachedCorruptionScan);

      // The person opens steam's details, and the details read is slow.
      const expander = steamExpander(shown());
      assert.ok(expander, 'the steam row was not drawn, so this case proves nothing');
      expander.props.onClick();
      await page.settle();
      assert.equal(heldOf('details').length, 1, 'opening steam sent no details read');

      // A finished database reset reads the saved scan again, without the refresh spinner.
      hub.deliver('DatabaseResetProgress', { status: 'completed' });
      await page.settle();
      assert.equal(heldOf('cached').length, 1, 'the reset sent no saved-scan read');

      // The person starts a scan while both reads are out; the server accepts it.
      const scanAction = shown().find(
        (element) =>
          element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
      );
      assert.ok(scanAction, 'the scan action was not drawn');
      scanAction.props.onClick();
      await page.settle();

      for (const step of order) {
        if (step === 'answerSavedRead') {
          await page.answer(heldOf('cached'), cachedCorruptionScan);
        } else {
          await page.answer(heldOf('details'), DETAIL_ROWS);
        }
      }

      // Another job holds the cache, so the run is listed as queued and the rows draw again.
      runs = [QUEUED_SCAN];
      await page.settle();

      // Answer whatever the card asked for since, so nothing is out when it is read.
      for (let pass = 0; pass < 4 && page.reads.length > 0; pass += 1) {
        await page.answer(heldOf('cached'), cachedCorruptionScan);
        await page.answer(heldOf('details'), DETAIL_ROWS);
      }
      assert.equal(page.reads.length, 0, 'the card kept sending reads');

      const tree = shown();
      assert.ok(steamExpander(tree), `${order.join(' -> ')}: the rows did not draw while queued`);
      const detailsSpinner = tree.find(
        (element) =>
          element.type?.name === 'LoadingState' &&
          element.props.message === 'management.corruption.loadingDetails'
      );
      if (detailsSpinner) {
        wrong.push(
          `${order.join(' -> ')}: steam shows "management.corruption.loadingDetails" with no details read out`
        );
      }
    } finally {
      page.unmount();
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `after the scan start retired steam's details read, its spinner stayed with nothing behind it: ${wrong.join('; ')}`
  );
});

test('the game picker ends "Clearing" once the clear it was closed during answers', async () => {
  const wrong = [];

  for (const outcome of ['answered', 'refused']) {
    for (const order of ordersOf(['answerClear', 'reopenPicker'])) {
      const clear = deferred();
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
        fetch: async (url) => ({
          ok: true,
          json: async () =>
            String(url).endsWith('/games') ? [{ appId: '10', name: 'Portal 2' }] : {}
        }),
        api: {
          getPrefillCachedApps: () => Promise.resolve([{ appId: '10' }]),
          getPrefillCacheStatus: () => Promise.resolve({ outdatedAppIds: [], unknownAppIds: [] }),
          clearAllPrefillCache: () => clear.promise
        }
      });

      try {
        await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
        await panel.settle();
        assert.equal(panel.propsOf('GameSelectionModal').opened, true, 'the picker opened');

        // The person confirms "Clear all cached", then closes the picker before it answers.
        const clearing = panel.propsOf('GameSelectionModal').onClearAllCache();
        await panel.settle();
        assert.equal(
          panel.propsOf('GameSelectionModal').isClearingAllCache,
          true,
          'the clear did not start, so this case proves nothing'
        );
        panel.propsOf('GameSelectionModal').onClose();
        await panel.settle();

        for (const step of order) {
          if (step === 'answerClear') {
            if (outcome === 'answered') clear.resolve(undefined);
            else clear.reject(new Error('refused'));
            await clearing.catch(() => undefined);
          } else {
            await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
          }
          await panel.settle();
        }

        const picker = panel.propsOf('GameSelectionModal');
        assert.equal(picker.opened, true, 'the picker did not open again');
        if (picker.isClearingAllCache) {
          wrong.push(`${outcome}, ${order.join(' -> ')}: the picker still shows "Clearing"`);
        }
      } finally {
        panel.unmount();
      }
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `the clear has answered, but the reopened picker keeps Clear all disabled as busy: ${wrong.join('; ')}`
  );
});
