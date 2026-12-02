import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, dashboardBatch } from './live-refetch-harness.mjs';
import { openTab, resize, showCardTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard with no downloads at all, in the built app (run `npm run build` first) with every
// API answer faked, on the Live range. The Service Analytics card's empty state is the model: its
// well (the darker box that holds the empty message) reaches down to the card's content bottom
// with the message centered in it. The Downloads card's empty state does the same, on its Recent
// view at 1440, 1024 and 390 px and on its Active view with nothing downloading at 1440 and 1024 px:
// the space between the bottom of its well and the next thing drawn below it in the card (or the
// card's content bottom) is no larger than the model's by more than `SLACK_PX`, and its message
// sits centered in its well. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 1024, 390];
const ACTIVE_WIDTHS = [1440, 1024];
const ACTIVE_TAB_KEY = 'dashboard.downloadsPanel.active';
const MODEL_CARD = '.service-chart-panel';
const CARD = '.recent-downloads-panel';
const EMPTY = '.empty-state';
// How much more open space under its well the Downloads card may leave than the model, in px: one
// step of the cards' own 24 px padding.
const SLACK_PX = 24;
// How far the message's center may sit from its well's center, in px.
const CENTER_PX = 2;

/**
 * Runs in the page: for the card `card`, its empty message's box, the box of the well that holds
 * it (the nearest box around it with a fill of its own), and the open space between the well's
 * bottom and the top of the next element drawn below it in the card, or the card's content bottom
 * when nothing is drawn below it. `null` when the card draws no empty message.
 */
const emptyWell = ({ card, empty }) => {
  const panel = globalThis.document.querySelector(card);
  const message = [...(panel?.querySelectorAll(empty) ?? [])].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  if (!panel || !message) return null;
  const clear = 'rgba(0, 0, 0, 0)';
  let well = message;
  while (well !== panel && globalThis.getComputedStyle(well).backgroundColor === clear) {
    well = well.parentElement;
  }
  const wellBox = well.getBoundingClientRect();
  const panelBox = panel.getBoundingClientRect();
  const contentBottom =
    panelBox.bottom - parseFloat(globalThis.getComputedStyle(panel).paddingBottom);
  const below = [...panel.querySelectorAll('*')]
    .filter((element) => !well.contains(element))
    .map((element) => element.getBoundingClientRect())
    .filter((box) => box.width > 0 && box.height > 0 && box.top >= wellBox.bottom - 1)
    .map((box) => box.top);
  const messageBox = message.getBoundingClientRect();
  return {
    well: { top: wellBox.top, bottom: wellBox.bottom },
    message: { top: messageBox.top, bottom: messageBox.bottom },
    nextTop: Math.min(contentBottom, ...below),
    space: Math.min(contentBottom, ...below) - wellBox.bottom
  };
};

/** Opens the Dashboard at `width` on the Live range with no downloads to show. */
const openEmptyDashboard = async (browser, width) => {
  const answer = server(adminAnswers);
  const route = async (route) => {
    if (route.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      await route.fulfill({ json: dashboardBatch() });
    } else {
      await answer(route);
    }
  };
  const opened = await openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_time_range: 'live' },
    route,
    tab: 'dashboard',
    shown: `${CARD} ${EMPTY}`
  });
  await resize(opened.page, width);
  await opened.page.evaluate(settle);
  return opened;
};

const tenths = (value) => Math.round(value * 10) / 10;

/**
 * What is wrong with the Downloads card's empty state `read` against the model `model`: open space
 * under its well beyond the model's, or a message off its well's center. `where` names the case.
 */
const unfilled = (read, model, where) => {
  const wrong = [];
  if (read.space > model.space + SLACK_PX) {
    wrong.push(
      `${where}: the Downloads card leaves ${tenths(read.space)} px empty under its well (${tenths(read.well.top)}..${tenths(read.well.bottom)}, next drawn at ${tenths(read.nextTop)}), where the Service Analytics card leaves ${tenths(model.space)} px`
    );
  }
  const offCenter =
    (read.message.top + read.message.bottom) / 2 - (read.well.top + read.well.bottom) / 2;
  if (Math.abs(offCenter) > CENTER_PX) {
    wrong.push(
      `${where}: the Downloads card's empty message sits ${tenths(offCenter)} px off its well's center`
    );
  }
  return wrong;
};

test(
  "the Dashboard Downloads card's empty state fills its card the way the Service Analytics card's does",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openEmptyDashboard(browser, width);
        try {
          const model = await page.evaluate(emptyWell, { card: MODEL_CARD, empty: EMPTY });
          const read = await page.evaluate(emptyWell, { card: CARD, empty: EMPTY });
          assert.ok(model, `${width} px: the Service Analytics card drew no empty state`);
          assert.ok(read, `${width} px: the Downloads card drew no empty state`);
          wrong.push(...unfilled(read, model, `${width} px`));
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's empty state does not fill its card:\n${wrong.join('\n')}`
      );
    })
);

test(
  "the Dashboard Downloads card's Active view with nothing downloading fills its card the way the Service Analytics card's empty state does",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of ACTIVE_WIDTHS) {
        const { context, page } = await openEmptyDashboard(browser, width);
        try {
          await showCardTab(page, CARD, ACTIVE_TAB_KEY);
          await page.locator(`${CARD} ${EMPTY}`).first().waitFor({ state: 'visible' });
          await page.evaluate(settle);
          const model = await page.evaluate(emptyWell, { card: MODEL_CARD, empty: EMPTY });
          const read = await page.evaluate(emptyWell, { card: CARD, empty: EMPTY });
          assert.ok(model, `${width} px: the Service Analytics card drew no empty state`);
          assert.ok(read, `${width} px: the Downloads card's Active view drew no empty state`);
          wrong.push(...unfilled(read, model, `${width} px, Active`));
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's Active empty state does not fill its card:\n${wrong.join('\n')}`
      );
    })
);
