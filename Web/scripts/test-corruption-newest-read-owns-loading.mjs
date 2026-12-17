import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore, readsSentBy } from './component-hooks.mjs';
import { elementsIn, ofType, textsIn } from './component-tree.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';

/**
 * Management > Storage > Corruption: a saved-scan read that a newer read has replaced must leave
 * the card alone. Its failure may not end the newer read's loading or refresh state, and may not
 * put an error box over the newer read's results, in any order the two reads end.
 */

const LOADING = 'management.corruption.loadingCachedData';
const NO_SAVED_SCAN = 'management.corruption.emptyStates.noCachedData.title';

const structuralScan = {
  ...cachedCorruptionScan,
  scanId: '22222222-3333-4444-8555-666666666666',
  detectionMethod: 'structural',
  settings: { minStableAgeSeconds: 600, maxPrefixBytes: 65_535 },
  detectionCounts: { structural: 6 },
  coverage: {
    filesSeen: 100,
    filesChecked: 100,
    consistent: 94,
    bytesRead: 65_535,
    sparseFiles: 0,
    skippedByReason: {},
    ioErrors: 0
  }
};

/**
 * The shipped Corruption card whose saved-scan reads are held until the test answers them. Its
 * context hooks hand back the same functions on every draw, as the app's providers do, so the
 * first-load effect sends a read only when the card asks for one.
 */
const mountCard = () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const noop = () => undefined;
  const notifications = { runs: [], addNotification: noop, isAnyRemovalRunning: false };
  const errorHandler = { notifyError: noop };
  const successNotifier = { notifySuccess: noop };
  let card;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => notifications,
    useErrorHandler: () => errorHandler,
    useNotifySuccess: () => successNotifier,
    ApiService: {
      getCachedCorruptionDetection: (...args) => card.held('cached')(...args),
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  card = { ...heldPage(drawOnce, unmount), hub };
  card.screen = () => {
    const tree = card.drawOnce();
    const elements = elementsIn(tree, () => undefined);
    const loadItem = elements.find(
      (element) =>
        element.type?.name === 'ActionMenuItem' && element.props.children === 'common.load'
    );
    return {
      loading: textsIn(tree).includes(LOADING),
      noSavedScan: ofType(tree, 'EmptyState').some(
        (element) => element.props.title === NO_SAVED_SCAN
      ),
      error: ofType(tree, 'ErrorBlock').length > 0,
      loadDisabled: loadItem?.props.disabled,
      load: () => loadItem.props.onClick(),
      pickMethod: (method) =>
        elements
          .find(
            (element) =>
              element.type?.name === 'EnhancedDropdown' &&
              element.props.dropdownTitle === 'management.corruption.methodTitle'
          )
          .props.onChange(method)
    };
  };
  return card;
};

test('a replaced Load read that fails leaves Load busy until the scan reload answers, in every order', async () => {
  const ORDERS = [
    ['the Load read fails', 'the scan reload starts', 'the scan reload answers'],
    ['the scan reload starts', 'the Load read fails', 'the scan reload answers'],
    ['the scan reload starts', 'the scan reload answers', 'the Load read fails']
  ];
  const wrong = [];
  for (const order of ORDERS) {
    const card = mountCard();
    try {
      await card.settle();
      assert.equal(card.reads.length, 1, 'the card did not send exactly one first read');
      await card.answer([card.reads[0]], cachedCorruptionScan);
      const [loadRead] = await readsSentBy(card, () => card.screen().load());
      assert.ok(loadRead, 'the Load click sent no saved-scan read');
      let reloadRead = null;
      let reloadOut = false;
      const steps = {
        'the Load read fails': async () => {
          loadRead.reject(new Error('saved-scan read failed'));
          await card.settle();
        },
        'the scan reload starts': async () => {
          [reloadRead] = await readsSentBy(card, () =>
            card.hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' })
          );
          assert.ok(reloadRead, 'the scan end sent no saved-scan read');
          reloadOut = true;
        },
        'the scan reload answers': async () => {
          await card.answer([reloadRead], cachedCorruptionScan);
          reloadOut = false;
        }
      };
      for (const step of order) {
        await steps[step]();
        const screen = card.screen();
        if (reloadOut && screen.loadDisabled !== true) {
          wrong.push(
            `${order.join(', then ')}: after "${step}" Load was enabled while the scan reload was still out`
          );
        }
      }
      const end = card.screen();
      if (end.error || end.loadDisabled !== false || end.noSavedScan) {
        wrong.push(
          `${order.join(', then ')}: at the end the card showed ${JSON.stringify({
            error: end.error,
            loadDisabled: end.loadDisabled,
            noSavedScan: end.noSavedScan
          })}, not the reload's results with Load enabled`
        );
      }
    } finally {
      card.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('after a method switch a failed first read never shows "No saved scan" while the new read is out, in every order', async () => {
  const ORDERS = [
    ['the first read fails', 'the new method read answers'],
    ['the new method read answers', 'the first read fails']
  ];
  const wrong = [];
  for (const order of ORDERS) {
    const card = mountCard();
    try {
      await card.settle();
      assert.equal(card.reads.length, 1, 'the card did not send exactly one first read');
      const [firstRead] = card.reads;
      assert.equal(firstRead.args[0], 'repeated_miss', 'the first read was not for repeated miss');
      const sent = await readsSentBy(card, () => card.screen().pickMethod('structural'));
      assert.deepEqual(
        sent.map((read) => read.args[0]),
        ['structural'],
        'the method switch did not send one structural read'
      );
      const [newRead] = sent;
      let newReadOut = true;
      const steps = {
        'the first read fails': async () => {
          firstRead.reject(new Error('saved-scan read failed'));
          await card.settle();
        },
        'the new method read answers': async () => {
          await card.answer([newRead], structuralScan);
          newReadOut = false;
        }
      };
      for (const step of order) {
        await steps[step]();
        const screen = card.screen();
        if (newReadOut && (!screen.loading || screen.noSavedScan)) {
          wrong.push(
            `${order.join(', then ')}: after "${step}" the card showed ${JSON.stringify({
              loading: screen.loading,
              noSavedScan: screen.noSavedScan
            })} while the structural read was still out`
          );
        }
      }
      const end = card.screen();
      if (end.loading || end.noSavedScan || end.error) {
        wrong.push(
          `${order.join(', then ')}: at the end the card showed ${JSON.stringify({
            loading: end.loading,
            noSavedScan: end.noSavedScan,
            error: end.error
          })}, not the structural scan`
        );
      }
    } finally {
      card.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
