import assert from 'node:assert/strict';
import { makeBaseStub, TWELVE_RUNS } from './live-refetch-harness.mjs';
import { openTab, takesPress } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

/**
 * The notification bar of the built app with twelve cards and the sticky notifications switched
 * off. The list then moves with the page, so it has no height limit and no scroll box of its own,
 * and its last card is reached by scrolling the page. Needs a build and `PLAYWRIGHT_PATH`.
 */

const CARDS = TWELVE_RUNS.length;
const PREFERENCES = '/api/user-preferences';

/** Runs in the page: how the list of cards stands on it. Then scrolls the page to the last card. */
const measureList = () => {
  const cards = [...globalThis.document.querySelectorAll('.notification-card')];
  const last = cards.at(-1);
  let ownBoxes = 0;
  for (let box = last.parentElement; box !== globalThis.document.body; box = box.parentElement)
    if (
      ['auto', 'scroll'].includes(globalThis.getComputedStyle(box).overflowY) &&
      box.scrollHeight > box.clientHeight
    )
      ownBoxes += 1;
  globalThis.scrollBy(0, last.getBoundingClientRect().bottom - globalThis.innerHeight);
  return { cards: cards.length, sticks: last.closest('.sticky') !== null, ownBoxes };
};

for (const width of [1440, 1024])
  browserTest(
    `a notification list that does not stick scrolls with the page, at ${width} px`,
    async (browser) => {
      const stub = makeBaseStub(TWELVE_RUNS);
      stub[PREFERENCES] = { ...stub[PREFERENCES], disableStickyNotifications: true };
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        route: server(stub),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        const last = page.locator('.notification-card').nth(CARDS - 1);
        await last.waitFor({ state: 'attached' });
        await page.evaluate(settle);
        const list = await page.evaluate(measureList);
        assert.deepEqual(
          { ...list, lastReached: await last.evaluate(takesPress) },
          { cards: CARDS, sticks: false, ownBoxes: 0, lastReached: true }
        );
      } finally {
        await context.close();
      }
    }
  );
