import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { elementsIn, ofType } from './component-tree.mjs';
import {
  cachedCorruptionScan,
  corruptionManagerOn,
  heldTimers,
  scanRow
} from './removal-managers.mjs';

/**
 * Management > Logs & Cache > Corruption: the server keeps one saved scan for each detection
 * method. Picking the other method shows that method's saved scan. Changing the sensitivity or the
 * time span clears the rows, which were found with other settings, and the card says why. Neither
 * may read "No saved scan available", which stays the answer only when the server has none. A picked
 * value stays until the person presses Load or picks again, whatever reads the saved scan meanwhile.
 */

const CARD_TEXT = 'management.corruption.';
const NO_SAVED_SCAN = `${CARD_TEXT}emptyStates.noCachedData.title`;
const HIDDEN_SCAN = `${CARD_TEXT}emptyStates.hiddenScan.title`;
const LOAD_FAILED = `${CARD_TEXT}errors.loadCachedData`;
const STEAM_ROW = `${CARD_TEXT}expandDetails {"service":"steam"}`;
const EPIC_ROW = `${CARD_TEXT}expandDetails {"service":"epic"}`;

const structuralScan = {
  ...scanRow('22222222-3333-4444-8555-666666666666', '2026-11-29T00:00:00Z', true),
  hasCachedResults: true,
  corruptionCounts: { epic: 1 },
  lastDetectionTime: '2026-11-29T00:00:00Z'
};
const BOTH_SAVED = { repeated_miss: cachedCorruptionScan, structural: structuralScan };
const NONE_SAVED = {
  repeated_miss: { hasCachedResults: false },
  structural: { hasCachedResults: false }
};

/** The card over a server that holds the scans `saved`, with its first read answered. */
const openCard = async (saved) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const noop = () => undefined;
  // The context hooks hand back the same functions on every draw, as the app's providers do.
  const notifications = { runs: [], addNotification: noop, isAnyRemovalRunning: false };
  const errorHandler = { notifyError: noop };
  const successNotifier = { notifySuccess: noop };
  let page;
  // The callbacks the last draw handed the reconnect and the repair-end hooks.
  const resync = {};
  const starts = [];
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => notifications,
    useErrorHandler: () => errorHandler,
    useNotifySuccess: () => successNotifier,
    useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
    useReconnectRefetch: (_isConnected, refetch) => {
      resync.reconnect = refetch;
    },
    useRepairEnd: (_types, refetch) => {
      resync.repairEnd = refetch;
    },
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      startCorruptionDetection: async (...args) => {
        starts.push(args);
        return { operationId: `scan-${starts.length}`, status: 'running', message: '' };
      },
      getFetchOptions: (options) => options ?? {}
    }
  });
  page = heldPage(
    () => draw(() => Manager({ authMode: 'authenticated', mockMode: false })),
    unmount
  );
  /** Answers every saved-scan read the card sent with the scan of the method it asked for. */
  const answerReads = async () => {
    await page.settle();
    for (let pass = 0; pass < 4 && page.reads.length > 0; pass += 1)
      for (const read of [...page.reads]) await page.answer([read], saved[read.args[0]]);
  };
  /** Every text of the card, labels and reasons included. */
  const texts = () =>
    new Set(
      elementsIn(page.drawOnce())
        .flatMap((element) => Object.values(element.props).flat())
        .filter((value) => typeof value === 'string' && value.startsWith(CARD_TEXT))
    );
  const pickerOf = (dropdownTitle) => {
    const picker = ofType(page.drawOnce(), 'EnhancedDropdown').find(
      (element) => element.props.dropdownTitle === `${CARD_TEXT}${dropdownTitle}`
    );
    assert.ok(picker, `the card drew no picker ${dropdownTitle}`);
    return picker;
  };
  const choose = (dropdownTitle, value) => {
    const picker = pickerOf(dropdownTitle);
    assert.notEqual(picker.props.value, value, `${dropdownTitle} already stands on ${value}`);
    picker.props.onChange(value);
  };
  const pick = async (dropdownTitle, value) => {
    choose(dropdownTitle, value);
    await answerReads();
  };
  /** The sensitivity and the time span the pickers stand on. */
  const picked = () => [
    pickerOf('sensitivityTitle').props.value,
    pickerOf('evidenceLookbackTitle').props.value
  ];
  /** Presses `label` in the actions menu of the card and leaves the read it sends open. */
  const press = async (label) => {
    const item = elementsIn(page.drawOnce(), noop).find(
      (element) => element.type?.name === 'ActionMenuItem' && element.props.children === label
    );
    assert.ok(item, `the card drew no action ${label}`);
    assert.ok(!item.props.disabled, `${label} is switched off`);
    item.props.onClick();
    await page.settle();
  };
  const retry = async () => {
    ofType(page.drawOnce(), 'ErrorBlock')[0].props.onRetry();
    await answerReads();
  };
  const failReads = async () => {
    assert.ok(page.reads.length > 0, 'the card sent no read of the saved scan');
    for (const read of page.reads.splice(0)) read.reject(new Error('the read failed'));
    await page.settle();
  };
  await answerReads();
  return {
    texts,
    pick,
    choose,
    picked,
    press,
    retry,
    answerReads,
    failReads,
    reads: page.reads,
    settle: page.settle,
    starts,
    resync,
    deliver: hub.deliver,
    unmount
  };
};

/** The saved repeated-miss scan, found with another sensitivity and time span. */
const savedWith = (threshold, lookbackDays) => ({
  ...cachedCorruptionScan,
  settings: { threshold, lookbackDays }
});

const scanEnd = (outcome) => (card) =>
  card.deliver('CorruptionDetectionComplete', { detectionMethod: 'repeated_miss', ...outcome });
const ownScanEnd = (outcome) => async (card) => {
  await card.press('common.scan');
  scanEnd(outcome)(card);
};
/** Everything that reads the saved scan again without the person asking for it. */
const READS_BY_THEMSELVES = {
  'a reconnect': (card) => card.resync.reconnect(),
  'the end of the repair after a removal': (card) => card.resync.repairEnd(),
  'the end of a removal': (card) =>
    card.deliver('CorruptionRemovalComplete', {
      service: 'steam',
      detectionMethod: 'repeated_miss',
      success: true
    }),
  'a database reset': (card) => card.deliver('DatabaseResetProgress', { status: 'completed' }),
  "another client's scan": scanEnd({ success: true }),
  'an own scan that was canceled': ownScanEnd({ success: false, canceled: true }),
  'an own scan that failed': ownScanEnd({ success: false, error: 'scan failed' })
};
const PICKS = [
  ['sensitivity', 'sensitivityTitle', '10', ['10', '30']],
  ['time span', 'evidenceLookbackTitle', '7', ['3', '7']]
];

/** The pick stands, the rows found with other values stay off the card, and the card says so. */
const assertPickHolds = (card, values, when) => {
  assert.deepEqual(card.picked(), values, `${when}: the pickers left the pick`);
  const shown = card.texts();
  assert.ok(!shown.has(STEAM_ROW), `${when}: rows found with other values stand beside the pick`);
  assert.ok(shown.has(HIDDEN_SCAN), `${when}: the card does not say that the saved scan is hidden`);
};
const assertDrawn = (card, values, when) => {
  assert.deepEqual(card.picked(), values, `${when}: the pickers differ from the scan`);
  const shown = card.texts();
  assert.ok(shown.has(STEAM_ROW), `${when}: the scan is not shown`);
  assert.ok(!shown.has(HIDDEN_SCAN), `${when}: the card calls the scan hidden`);
};
/** Runs `steps` on a card that shows the saved scan, over a server whose scans the steps may replace. */
const onCard = async (steps) => {
  const saved = { ...BOTH_SAVED };
  const card = await openCard(saved);
  try {
    assertDrawn(card, ['3', '30'], 'on open');
    await steps(card, saved);
  } finally {
    card.unmount();
  }
};

test('picking the other detection method shows the saved scan of that method', async () => {
  const card = await openCard(BOTH_SAVED);
  try {
    assert.ok(card.texts().has(STEAM_ROW), 'the card did not open on its saved scan');

    await card.pick('methodTitle', 'structural');
    const structural = card.texts();
    assert.ok(
      !structural.has(NO_SAVED_SCAN),
      'after picking the structural method the card says there is no saved scan, while the server holds one'
    );
    assert.ok(structural.has(EPIC_ROW), 'the saved structural scan is not shown');
    assert.ok(!structural.has(STEAM_ROW), 'the rows of the other method are still shown');

    await card.pick('methodTitle', 'repeated_miss');
    const repeatedMiss = card.texts();
    assert.ok(!repeatedMiss.has(NO_SAVED_SCAN), 'back on the first method its scan is not found');
    assert.ok(repeatedMiss.has(STEAM_ROW), 'back on the first method its scan is not shown');
  } finally {
    card.unmount();
  }
});

for (const [name, dropdownTitle, value] of [
  ['sensitivity', 'sensitivityTitle', '10'],
  ['time span', 'evidenceLookbackTitle', '7']
])
  test(`changing the ${name} clears the rows and says why, not that there is no saved scan`, async () => {
    const card = await openCard(BOTH_SAVED);
    try {
      const before = card.texts();
      assert.ok(before.has(STEAM_ROW), 'the card did not open on its saved scan');

      await card.pick(dropdownTitle, value);
      const after = card.texts();
      assert.ok(!after.has(STEAM_ROW), 'rows found with other settings are still shown');
      assert.ok(
        !after.has(NO_SAVED_SCAN),
        `after a change of the ${name} the card says there is no saved scan, while the server holds one`
      );
      const added = [...after].filter(
        (text) => !before.has(text) && !text.startsWith(`${CARD_TEXT}emptyStates.noCachedData.`)
      );
      assert.notDeepEqual(added, [], `the card does not say why the ${name} change cleared it`);
    } finally {
      card.unmount();
    }
  });

for (const [name, dropdownTitle, value, values] of PICKS)
  for (const [reason, read] of Object.entries(READS_BY_THEMSELVES))
    test(`a picked ${name} stays after ${reason}, and the next Scan sends it`, () =>
      onCard(async (card) => {
        await card.pick(dropdownTitle, value);
        await read(card);
        await card.settle();
        assert.equal(card.reads.length, 1, `${reason} read no saved scan`);
        await card.answerReads();
        assertPickHolds(card, values, reason);

        await card.press('common.scan');
        assert.deepEqual(card.starts.at(-1).slice(0, 3), ['repeated_miss', ...values.map(Number)]);
      }));

for (const [reason, read] of Object.entries(READS_BY_THEMSELVES))
  test(`with nothing picked the pickers follow the scan ${reason} reads`, () =>
    onCard(async (card, saved) => {
      saved.repeated_miss = savedWith(5, 7);
      await read(card);
      await card.answerReads();
      assertDrawn(card, ['5', '7'], reason);
    }));

test('Load shows the saved scan with its own values, and later reads follow it again', () =>
  onCard(async (card, saved) => {
    await card.pick('sensitivityTitle', '10');
    await card.press('common.load');
    await card.answerReads();
    assertDrawn(card, ['3', '30'], 'after Load');

    saved.repeated_miss = savedWith(5, 7);
    card.resync.reconnect();
    await card.answerReads();
    assertDrawn(card, ['5', '7'], 'a reconnect after Load');
  }));

test('Load shows the saved scan when another read replaces it', () =>
  onCard(async (card) => {
    await card.pick('sensitivityTitle', '10');
    await card.press('common.load');
    card.resync.reconnect();
    await card.settle();
    assert.equal(card.reads.length, 2);
    await card.answerReads();
    assertDrawn(card, ['3', '30'], 'after the replaced Load');
  }));

test('Retry after a failed Load shows the saved scan', () =>
  onCard(async (card) => {
    await card.pick('evidenceLookbackTitle', '7');
    await card.press('common.load');
    await card.failReads();
    assert.ok(card.texts().has(LOAD_FAILED));
    assert.deepEqual(card.picked(), ['3', '7'], 'the pickers moved without an answer');
    await card.retry();
    assert.ok(!card.texts().has(LOAD_FAILED));
    assertDrawn(card, ['3', '30'], 'after Retry');
  }));

test('a pick made while Load is out counts again', () =>
  onCard(async (card) => {
    await card.pick('sensitivityTitle', '10');
    await card.press('common.load');
    card.choose('evidenceLookbackTitle', '7');
    await card.answerReads();
    assertPickHolds(card, ['10', '7'], 'after the answer of the Load');
    card.resync.reconnect();
    await card.answerReads();
    assertPickHolds(card, ['10', '7'], 'after a reconnect');
  }));

test('a scan that ran with the picked values is shown and ends the pick', () =>
  onCard(async (card, saved) => {
    await card.pick('sensitivityTitle', '10');
    saved.repeated_miss = savedWith(10, 30);
    await ownScanEnd({ success: true })(card);
    await card.answerReads();
    assertDrawn(card, ['10', '30'], 'after the scan');

    saved.repeated_miss = savedWith(5, 7);
    scanEnd({ success: true })(card);
    await card.answerReads();
    assertDrawn(card, ['5', '7'], "another client's scan after it");
  }));

test('Retry of a read that failed under a pick takes the error away and says the scan is hidden', () =>
  onCard(async (card) => {
    await card.pick('sensitivityTitle', '10');
    card.resync.reconnect();
    await card.settle();
    await card.failReads();
    assert.ok(card.texts().has(LOAD_FAILED));
    await card.retry();
    assert.ok(!card.texts().has(LOAD_FAILED), 'the error of the earlier read is still shown');
    assertPickHolds(card, ['10', '30'], 'after Retry');
  }));

test('a structural scan drawn in between leaves the pick of the other method', () =>
  onCard(async (card) => {
    await card.pick('sensitivityTitle', '10');
    await card.pick('methodTitle', 'structural');
    assert.ok(card.texts().has(EPIC_ROW), 'the saved structural scan is not shown');
    await card.pick('methodTitle', 'repeated_miss');
    assertPickHolds(card, ['10', '30'], 'back on the first method');
  }));

test('with no saved scan the card still says so after every picker change', async () => {
  const card = await openCard(NONE_SAVED);
  try {
    assert.ok(card.texts().has(NO_SAVED_SCAN));
    for (const [dropdownTitle, value] of [
      ['sensitivityTitle', '10'],
      ['evidenceLookbackTitle', '7'],
      ['methodTitle', 'structural']
    ]) {
      await card.pick(dropdownTitle, value);
      assert.ok(
        card.texts().has(NO_SAVED_SCAN),
        `${dropdownTitle}: the card hides that none exists`
      );
    }
  } finally {
    card.unmount();
  }
});
