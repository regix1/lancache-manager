import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore, readsSentBy } from './component-hooks.mjs';
import { elementsIn, ofType } from './component-tree.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';

/**
 * Management > Logs & Cache > Corruption, two rules of one card. A saved scan whose rows a picker
 * change took off the card stays known, whatever read was out at that moment. A scan whose ending
 * never reached the page ends its own start and no newer one.
 */

const CARD_TEXT = 'management.corruption.';
const HIDDEN = `${CARD_TEXT}emptyStates.hiddenScan.title`;
const NONE = `${CARD_TEXT}emptyStates.noCachedData.title`;
const STEAM_ROW = `${CARD_TEXT}expandDetails {"service":"steam"}`;
const NO_SCAN = { hasCachedResults: false };

/** The card with every saved-scan read, scan start and run end held until the test answers it. */
const mountCard = () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const noop = () => undefined;
  const errorHandler = { notifyError: noop };
  const successNotifier = { notifySuccess: noop };
  const runEnds = new Map();
  const notifications = {
    runs: [],
    addNotification: noop,
    isAnyRemovalRunning: false,
    waitForRunEnd: (operationId) =>
      new Promise((resolve) => {
        runEnds.set(operationId, () => resolve({ operationId, status: 'completed' }));
      })
  };
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => notifications,
    useErrorHandler: () => errorHandler,
    useNotifySuccess: () => successNotifier,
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
  const elements = () => elementsIn(page.drawOnce(), () => undefined);
  const picker = (title) =>
    elements().find((element) => element.props.dropdownTitle === `${CARD_TEXT}${title}`);
  return {
    ...page,
    hub,
    pick: async (title, value) => {
      picker(title).props.onChange(value);
      await page.settle();
    },
    answerReads: async (saved) => {
      for (const read of page.reads.filter(({ api }) => api === 'cached'))
        await page.answer([read], saved);
    },
    emptyTitle: () => ofType(page.drawOnce(), 'EmptyState')[0]?.props.title,
    hasSteamRow: () => elements().some((element) => element.props['aria-label'] === STEAM_ROW),
    removeReasons: () =>
      elements()
        .filter(
          (element) =>
            element.type?.name === 'DisabledActionGate' &&
            element.props.label === `${CARD_TEXT}removeAllSuspects`
        )
        .map((element) => element.props.reason),
    deleteSaved: async (scanId) => {
      elements()
        .find((element) => typeof element.props.onCurrentSnapshotDeleted === 'function')
        .props.onCurrentSnapshotDeleted(scanId);
      await page.settle();
    },
    busy: () => picker('methodTitle').props.disabled,
    /** Clicks Scan and answers its start with a running scan `operationId`, when one was sent. */
    scan: async (operationId) => {
      const sent = await readsSentBy(page, () =>
        elements()
          .find(
            (element) =>
              element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
          )
          .props.onClick()
      );
      const starts = sent.filter(({ api }) => api === 'start');
      await page.answer(starts, { operationId, status: 'running', message: '' });
      return starts.length;
    },
    endRun: async (operationId) => {
      runEnds.get(operationId)?.();
      await page.settle();
    }
  };
};

test('a second picker change in a row still knows the scan the first one hid', async () => {
  const card = mountCard();
  try {
    await card.settle();
    await card.answerReads(cachedCorruptionScan);
    await card.pick('sensitivityTitle', '10');
    await card.pick('evidenceLookbackTitle', '7');
    assert.equal(card.emptyTitle(), HIDDEN);
    assert.deepEqual(card.removeReasons(), [HIDDEN], 'Remove all gives the same reason');
  } finally {
    card.unmount();
  }
});

for (const [name, startRead] of [
  ['the first read', undefined],
  [
    'the read after a scan',
    (card) => card.hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' })
  ],
  [
    'the read after a removal',
    (card) =>
      card.hub.deliver('CorruptionRemovalComplete', {
        operationId: 'removal',
        service: 'steam',
        detectionMethod: 'repeated_miss'
      })
  ]
])
  test(`a picker change while ${name} is out leaves the card saying what the answer held`, async () => {
    for (const [saved, expected] of [
      [cachedCorruptionScan, HIDDEN],
      [NO_SCAN, NONE]
    ]) {
      const card = mountCard();
      try {
        await card.settle();
        if (startRead) {
          await card.answerReads(NO_SCAN);
          startRead(card);
          await card.settle();
        }
        assert.ok(card.reads.length > 0, 'no read is out, so this case proves nothing');
        await card.pick('sensitivityTitle', '10');
        await card.answerReads(saved);
        assert.equal(card.emptyTitle(), expected);
        assert.equal(card.hasSteamRow(), false, 'rows found with other settings are shown');
      } finally {
        card.unmount();
      }
    }
  });

test('deleting the hidden scan reads again, and then no scan is saved', async () => {
  const card = mountCard();
  try {
    await card.settle();
    await card.answerReads(cachedCorruptionScan);
    await card.pick('sensitivityTitle', '10');
    assert.equal(card.emptyTitle(), HIDDEN);
    await card.deleteSaved(cachedCorruptionScan.scanId);
    assert.equal(card.reads.length, 1, 'the delete sent no read');
    await card.answerReads(NO_SCAN);
    assert.equal(card.emptyTitle(), NONE);
  } finally {
    card.unmount();
  }
});

test('a scan whose ending never arrived frees the card, and Scan starts a new one', async () => {
  const card = mountCard();
  try {
    await card.settle();
    await card.answerReads(cachedCorruptionScan);
    assert.equal(await card.scan('scan-1'), 1);
    assert.equal(card.busy(), true);
    await card.endRun('scan-1');
    assert.equal(card.busy(), false, 'the card stays busy after its scan ended');
    assert.equal(await card.scan('scan-2'), 1, 'a new click on Scan starts nothing');
  } finally {
    card.unmount();
  }
});

test('the late end of an earlier scan leaves a newer start busy', async () => {
  const card = mountCard();
  try {
    await card.settle();
    await card.answerReads(cachedCorruptionScan);
    await card.scan('scan-1');
    card.hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' });
    await card.settle();
    await card.answerReads(cachedCorruptionScan);
    assert.equal(card.busy(), false);
    assert.equal(await card.scan('scan-2'), 1);
    await card.endRun('scan-1');
    assert.equal(card.busy(), true, 'the end of the first scan ended the second start');
    await card.endRun('scan-2');
    assert.equal(card.busy(), false);
  } finally {
    card.unmount();
  }
});
