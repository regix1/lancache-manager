import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { t } from './prefill-panel.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';
import { operationBusyFor, ordersOf } from './transpile-module.mjs';

/**
 * Management > Storage > Corruption: the person clicks Scan while the card's first saved-scan read
 * is still out, and another job holds the cache, so the server parks the scan on a waiting card.
 * When that waiting scan ends without running (the person cancels it, or a download starts and it
 * is declined), no scan end event comes. The card must still show the saved scan, in every order
 * the start's answer, the waiting card's listing, the first read's answer and the waiting card's
 * end arrive in. When the person picked another sensitivity before that click, the scan did not run
 * with it, so the card keeps the pick and says that the saved scan is hidden.
 */

const PICKED_SENSITIVITY = '10';

const ENDINGS = {
  'the person cancels the waiting scan': { status: 'canceled', canceled: true },
  'a download starts and the waiting scan is declined': { status: 'completed', canceled: false }
};

const STEPS = [
  'the start answers that the scan waits',
  'the waiting card is listed',
  'the first read answers',
  'the waiting scan ends'
];

// The waiting scan can only end once it is listed and the start has answered.
const possible = (order) =>
  order.indexOf('the waiting scan ends') > order.indexOf('the waiting card is listed') &&
  order.indexOf('the waiting scan ends') > order.indexOf('the start answers that the scan waits');

const endWaitingScans = async (picks) => {
  const wrong = [];
  let cases = 0;

  for (const [ending, end] of Object.entries(ENDINGS)) {
    for (const order of ordersOf(STEPS).filter(possible)) {
      cases += 1;
      const { hooks, draw, unmount } = hookStore();
      const hub = eventHub();
      const noop = () => undefined;
      // The context hooks hand back the same functions on every draw, as the app's providers do,
      // so the first-load effect sends a read only when the card asks for one.
      let notifications = { runs: [], addNotification: noop, isAnyRemovalRunning: false };
      const errorHandler = { notifyError: noop };
      const successNotifier = { notifySuccess: noop };
      const list = (runs) => {
        notifications = { ...notifications, runs };
      };
      let page;
      const Manager = corruptionManagerOn(hooks, heldTimers(), {
        API_BASE: '/api',
        fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
        useSignalR: () => hub,
        useNotifications: () => notifications,
        useErrorHandler: () => errorHandler,
        useNotifySuccess: () => successNotifier,
        useOperationBusy: (options) => operationBusyFor(options, notifications.runs),
        useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
        ApiService: {
          getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
          startCorruptionDetection: (...args) => page.held('start')(...args),
          getFetchOptions: (options) => options ?? {}
        }
      });
      page = heldPage(
        () => draw(() => Manager({ authMode: 'authenticated', mockMode: false })),
        unmount
      );
      const shown = () => elementsIn(page.drawOnce(), () => undefined);
      const heldOf = (api) => page.reads.filter((read) => read.api === api);
      const waitingCard = (status, details = {}) => ({
        id: 'waiting-scan',
        type: 'corruption_detection',
        status,
        details: { operationId: 'waiting-scan', detectionMethod: 'repeated_miss', ...details }
      });
      const label = `${ending}: ${order.join(' -> ')}`;

      try {
        await page.settle();
        const [firstRead] = heldOf('cached');
        assert.ok(firstRead, 'the card sent no first saved-scan read');
        const sensitivity = () =>
          shown().find(
            (element) =>
              element.type?.name === 'EnhancedDropdown' &&
              element.props.dropdownTitle === 'management.corruption.sensitivityTitle'
          );
        if (picks) sensitivity().props.onChange(PICKED_SENSITIVITY);

        // The person clicks Scan while the first read is still out.
        const scanAction = shown().find(
          (element) =>
            element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
        );
        assert.ok(scanAction, 'the scan action was not drawn');
        scanAction.props.onClick();
        await page.settle();
        const [start] = heldOf('start');
        assert.ok(start, 'the Scan click sent no start');

        const steps = {
          'the start answers that the scan waits': () =>
            page.answer([start], { operationId: 'waiting-scan', status: 'queued', message: '' }),
          'the waiting card is listed': async () => {
            list([waitingCard('queued')]);
            await page.settle();
          },
          'the first read answers': () => page.answer([firstRead], cachedCorruptionScan),
          'the waiting scan ends': async () => {
            list([waitingCard(end.status, end.canceled ? { canceled: true } : {})]);
            await page.settle();
          }
        };
        for (const step of order) {
          await steps[step]();
        }

        // Answer every saved-scan read the card asked for since, with the scan the server holds.
        for (let pass = 0; pass < 4 && heldOf('cached').length > 0; pass += 1) {
          await page.answer(heldOf('cached'), cachedCorruptionScan);
        }

        const tree = shown();
        const steamRow = tree.find(
          (element) =>
            element.props?.['aria-label'] ===
            t('management.corruption.expandDetails', { service: 'steam' })
        );
        const empty = tree.find((element) => element.type?.name === 'EmptyState')?.props.title;
        const noSavedScan = empty === 'management.corruption.emptyStates.noCachedData.title';
        if (picks) {
          const hidden = empty === 'management.corruption.emptyStates.hiddenScan.title';
          const { value } = sensitivity().props;
          if (steamRow || !hidden || value !== PICKED_SENSITIVITY)
            wrong.push(`${label}: sensitivity ${value}, empty card ${empty}`);
        } else if (!steamRow || noSavedScan) {
          wrong.push(
            `${label}: the card showed ${noSavedScan ? '"no saved scan"' : 'no saved scan rows'} while the server holds a saved scan`
          );
        }
      } finally {
        page.unmount();
      }
    }
  }

  assert.ok(cases > 0, 'no order was run');
  return wrong;
};

test('a scan that waited and ended without running leaves the saved scan on the card, in every order', async () => {
  const wrong = await endWaitingScans(false);
  assert.deepEqual(
    wrong,
    [],
    `a scan that waited and ended without running hid the saved scan: ${wrong.join('; ')}`
  );
});

test('a sensitivity picked before a scan that never ran stays, in every order', async () => {
  const wrong = await endWaitingScans(true);
  assert.deepEqual(wrong, [], `the pick was lost: ${wrong.join('; ')}`);
});
