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
 * may read "No saved scan available", which stays the answer only when the server has none.
 */

const CARD_TEXT = 'management.corruption.';
const NO_SAVED_SCAN = `${CARD_TEXT}emptyStates.noCachedData.title`;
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
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => notifications,
    useErrorHandler: () => errorHandler,
    useNotifySuccess: () => successNotifier,
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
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
  const pick = async (dropdownTitle, value) => {
    const picker = ofType(page.drawOnce(), 'EnhancedDropdown').find(
      (element) => element.props.dropdownTitle === `${CARD_TEXT}${dropdownTitle}`
    );
    assert.ok(picker, `the card drew no picker ${dropdownTitle}`);
    assert.notEqual(picker.props.value, value, `${dropdownTitle} already stands on ${value}`);
    picker.props.onChange(value);
    await answerReads();
  };
  await answerReads();
  return { texts, pick, unmount };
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
