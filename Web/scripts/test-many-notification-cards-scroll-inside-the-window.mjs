import assert from 'node:assert/strict';
import { makeBaseStub, TWELVE_RUNS } from './live-refetch-harness.mjs';
import { openTab, takesPress } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

/**
 * The notification bar of the built app with twelve full cards on a wide window. The bar sticks to
 * the top, so the list of cards ends inside the window and scrolls in a box of its own: the last
 * card and its button can be reached while the page stands at its top. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const CARDS = TWELVE_RUNS.length;

/** Runs in the page: scrolls the cards' own box to its end, and tells how the bar stands then. */
const scrollToLastCard = () => {
  const cards = [...globalThis.document.querySelectorAll('.notification-card')];
  const bar = cards[0].closest('.sticky');
  const barBottom = bar.getBoundingClientRect().bottom;
  let box = cards.at(-1).parentElement;
  while (box !== bar) {
    const { overflowY } = globalThis.getComputedStyle(box);
    if (['auto', 'scroll'].includes(overflowY) && box.scrollHeight > box.clientHeight) break;
    box = box.parentElement;
  }
  const ownBox = box !== bar;
  if (ownBox) box.scrollTop = box.scrollHeight;
  return {
    cards: cards.length,
    pageTop: globalThis.scrollY,
    endsInWindow: barBottom <= globalThis.innerHeight,
    ownBox
  };
};

for (const width of [1440, 1024])
  browserTest(
    `the last of ${CARDS} notification cards is reached inside the window, at ${width} px`,
    async (browser) => {
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        route: server(makeBaseStub(TWELVE_RUNS)),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        const last = page.locator('.notification-card').nth(CARDS - 1);
        await last.waitFor({ state: 'attached' });
        await page.evaluate(settle);
        const bar = await page.evaluate(scrollToLastCard);
        const buttons = await last.locator('button').all();
        const reached = await Promise.all(buttons.map((button) => button.evaluate(takesPress)));
        assert.deepEqual(
          { ...bar, buttons: buttons.length > 0, reached: reached.every(Boolean) },
          {
            cards: CARDS,
            pageTop: 0,
            endsInWindow: true,
            ownBox: true,
            buttons: true,
            reached: true
          },
          'the bar grows past the window, and its last cards are out of reach'
        );
      } finally {
        await context.close();
      }
    }
  );
