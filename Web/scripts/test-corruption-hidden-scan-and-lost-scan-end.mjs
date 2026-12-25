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
const READ_FAILED = 'the saved scan is unreadable';
/** A saved scan made with the sensitivity the tests pick, so it is drawn after the pick. */
const PICKED_SCAN = {
  ...cachedCorruptionScan,
  settings: { ...cachedCorruptionScan.settings, threshold: 10 }
};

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
    failReads: async (reads) => {
      for (const read of reads) {
        page.reads.splice(page.reads.indexOf(read), 1);
        read.reject(new Error(READ_FAILED));
      }
      await page.settle();
    },
    errorBox: () => ofType(page.drawOnce(), 'ErrorBlock')[0]?.props,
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

const READS = [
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
];

for (const [name, startRead] of READS)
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

for (const [name, startRead] of READS) {
  test(`${name} that fails after a picker change shows the error, and Retry loads`, async () => {
    const card = mountCard();
    try {
      await card.settle();
      if (startRead) {
        await card.answerReads(NO_SCAN);
        startRead(card);
        await card.settle();
      }
      assert.equal(card.reads.length, 1, 'no read is out, so this case proves nothing');
      await card.pick('sensitivityTitle', '10');
      await card.failReads([...card.reads]);
      assert.equal(card.errorBox()?.message, READ_FAILED, 'the card says nothing of the failure');
      assert.equal(card.errorBox().retrying, false, 'Retry stays busy');
      assert.equal(card.hasSteamRow(), false, 'the error draws rows');

      const [retry] = await readsSentBy(card, () => void card.errorBox().onRetry());
      assert.ok(retry, 'Retry sends no read');
      await card.answer([retry], PICKED_SCAN);
      assert.equal(card.errorBox(), undefined);
      assert.equal(card.hasSteamRow(), true, 'Retry loads no saved scan');
    } finally {
      card.unmount();
    }
  });

  test(`${name} that fails after a newer read answered shows no error`, async () => {
    const card = mountCard();
    try {
      await card.settle();
      if (startRead) {
        await card.answerReads(NO_SCAN);
        startRead(card);
        await card.settle();
      }
      const [older] = card.reads;
      await card.pick('sensitivityTitle', '10');
      const [newer] = await readsSentBy(card, () =>
        card.hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' })
      );
      assert.ok(older && newer, 'two reads are not out, so this case proves nothing');
      await card.answer([newer], PICKED_SCAN);
      await card.failReads([older]);
      assert.equal(card.errorBox(), undefined);
      assert.equal(card.hasSteamRow(), true, 'the newest answer left the card');
    } finally {
      card.unmount();
    }
  });
}

for (const [picker, value] of [
  ['sensitivityTitle', '10'],
  ['evidenceLookbackTitle', '7']
])
  test(`a failed read keeps its error through a pick of ${picker}, until a read answers`, async () => {
    const card = mountCard();
    try {
      await card.settle();
      await card.failReads([...card.reads]);
      await card.pick(picker, value);
      assert.equal(card.errorBox()?.message, READ_FAILED, 'the pick took the error away');
      assert.equal(card.emptyTitle(), undefined, 'the card claims that no scan is saved');

      const [retry] = await readsSentBy(card, () => void card.errorBox().onRetry());
      await card.pick(picker, picker === 'sensitivityTitle' ? '5' : '90');
      await card.answer([retry], cachedCorruptionScan);
      assert.equal(card.errorBox(), undefined, 'the answer leaves the error up');
      assert.equal(card.emptyTitle(), HIDDEN);
    } finally {
      card.unmount();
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

test('a saved-scan read that fails while a new scan runs shows the error until that scan ends', async () => {
  const card = mountCard();
  try {
    await card.settle();
    assert.equal(await card.scan('scan-1'), 1);
    assert.equal(card.reads.length, 1, 'no read is out, so this case proves nothing');
    await card.failReads([...card.reads]);
    assert.equal(card.errorBox()?.message, READ_FAILED);
    assert.equal(card.errorBox().retrying, false, 'the failed read left the loading state up');

    card.hub.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' });
    await card.settle();
    await card.answerReads(NO_SCAN);
    assert.equal(card.errorBox(), undefined, 'the answer after the scan leaves the old failure up');
  } finally {
    card.unmount();
  }
});
