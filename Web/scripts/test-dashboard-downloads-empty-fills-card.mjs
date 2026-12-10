import assert from 'node:assert/strict';
import test from 'node:test';
import {
  EMPTY_HEIGHTS,
  SLACK_PX as HEIGHT_SLACK_PX,
  adminAnswers,
  buildBatch,
  idleSpeeds,
  openEmptyDashboard
} from './live-refetch-harness.mjs';
import { openTab, resize, showCardTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard with no downloads to show, in the built app (run `npm run build` first) with every
// API answer faked, on the Live range. Both empty and loading cards keep their full height and
// fill their cards down to the footer or bottom padding, with empty messages centered inside their
// wells at 1440, 1024, 390, and 320 px, on both Recent and Active views and beside a card with
// rows. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 1024, 390, 320];
const ACTIVE_WIDTHS = [1440, 1024, 390, 320];
const ACTIVE_TAB_KEY = 'dashboard.downloadsPanel.active';
const MODEL_CARD = '.service-chart-panel';
const CARD = '.recent-downloads-panel';
const EMPTY = '.empty-state';
const SKELETON = '.recent-downloads-skeleton';
// How much more open space under its well the Downloads card may leave than the model, in px: one
// step of the cards' own 24 px padding.
const SLACK_PX = 24;
// How far the message's center may sit from its well's center, in px.
const CENTER_PX = 2;

/**
 * Runs in the page: for the card `card`, its target element's box, the box of the well that holds
 * it (the nearest box around it with a fill of its own), and the open space between the well's
 * bottom and the top of the next element drawn below it in the card, or the card's content bottom
 * when nothing is drawn below it. `null` when the card draws no target element.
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
    panel: { top: panelBox.top, bottom: panelBox.bottom, height: panelBox.height },
    well: { top: wellBox.top, bottom: wellBox.bottom },
    message: { top: messageBox.top, bottom: messageBox.bottom },
    nextTop: Math.min(contentBottom, ...below),
    space: Math.min(contentBottom, ...below) - wellBox.bottom
  };
};

const tenths = (value) => Math.round(value * 10) / 10;

/**
 * What is wrong with the Downloads card's empty state `read` against the model `model`: open space
 * under its well beyond the model's, unequal desktop card frames, or a message off its well's
 * center. `where` names the case and `width` distinguishes desktop from phone.
 */
const unfilled = (read, model, where, width) => {
  const wrong = [];
  if (read.space > model.space + SLACK_PX) {
    wrong.push(
      `${where}: the Downloads card leaves ${tenths(read.space)} px empty under its well (${tenths(read.well.top)}..${tenths(read.well.bottom)}, next drawn at ${tenths(read.nextTop)}), where the Service Analytics card leaves ${tenths(model.space)} px`
    );
  }
  if (width >= 1024 && Math.abs(read.panel.height - model.panel.height) > CENTER_PX) {
    wrong.push(
      `${where}: the Downloads card frame (${tenths(read.panel.height)} px) does not match Service Analytics (${tenths(model.panel.height)} px)`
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
          wrong.push(...unfilled(read, model, `${width} px`, width));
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
          wrong.push(...unfilled(read, model, `${width} px, Active`, width));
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

test(
  "the Dashboard Downloads card's empty and loading placeholders fill their card beside rows, inside a held desktop row, and while loading",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];

      // Empty Downloads beside a 1-service Service Analytics card at every width.
      const oneServiceBatch = buildBatch({ servicesCount: 1, downloadsCount: 0, gamesCount: 1 });
      const { context: ctxOne, page: pageOne } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': oneServiceBatch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': oneServiceBatch.detection
        }),
        tab: 'dashboard',
        shown: `${CARD} ${EMPTY}`
      });
      try {
        for (const width of WIDTHS) {
          await resize(pageOne, width);
          const read = await pageOne.evaluate(emptyWell, { card: CARD, empty: EMPTY });
          const model = await pageOne.evaluate((selector) => {
            const box = globalThis.document.querySelector(selector)?.getBoundingClientRect();
            return box && box.height > 0 ? { height: box.height } : null;
          }, MODEL_CARD);
          assert.ok(model, `${width} px (1svc/0dl): the Service Analytics card was not drawn`);
          const modelHeight = model.height;
          assert.ok(read, `${width} px (1svc/0dl): the Downloads card drew no empty state`);
          if (read.space > SLACK_PX) {
            wrong.push(
              `${width} px (1svc/0dl): Downloads leaves ${tenths(read.space)} px under its empty well`
            );
          }
          const offCenter =
            (read.message.top + read.message.bottom) / 2 - (read.well.top + read.well.bottom) / 2;
          if (Math.abs(offCenter) > CENTER_PX) {
            wrong.push(
              `${width} px (1svc/0dl): Downloads empty message sits ${tenths(offCenter)} px off center`
            );
          }
          if (width >= 1024 && Math.abs(read.panel.height - modelHeight) > CENTER_PX) {
            wrong.push(
              `${width} px (1svc/0dl): frames differ (${tenths(read.panel.height)} vs ${tenths(modelHeight)} px)`
            );
          }
          if (width < 1024) {
            const [analyticsEmptyHeight, downloadsEmptyHeight] = EMPTY_HEIGHTS[width];
            const downloadsFloor = downloadsEmptyHeight - HEIGHT_SLACK_PX;
            if (read.panel.height < downloadsFloor) {
              wrong.push(
                `${width} px (1svc/0dl): empty phone Downloads is ${tenths(read.panel.height)} px (< ${downloadsFloor} px)`
              );
            }
            if (modelHeight >= analyticsEmptyHeight - CENTER_PX) {
              wrong.push(
                `${width} px (1svc/0dl): 1-service phone Service Analytics stayed at ${tenths(modelHeight)} px instead of following content`
              );
            }
          }
        }
      } finally {
        await ctxOne.close();
      }

      // Held desktop row: switch from 32 Recent downloads to empty Active at 1440 px.
      const fullBatch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 20 });
      const { context: ctxHeld, page: pageHeld } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': fullBatch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': fullBatch.detection
        }),
        tab: 'dashboard',
        shown: `${CARD} .rdl-row`
      });
      try {
        await showCardTab(pageHeld, CARD, ACTIVE_TAB_KEY);
        await pageHeld.locator(`${CARD} ${EMPTY}`).first().waitFor({ state: 'visible' });
        await pageHeld.evaluate(settle);
        const read = await pageHeld.evaluate(emptyWell, { card: CARD, empty: EMPTY });
        assert.ok(read, '1440 px (held Active): Downloads drew no empty state');
        if (read.space > SLACK_PX) {
          wrong.push(
            `1440 px (held Active): Downloads leaves ${tenths(read.space)} px under its empty well`
          );
        }
        const offCenter =
          (read.message.top + read.message.bottom) / 2 - (read.well.top + read.well.bottom) / 2;
        if (Math.abs(offCenter) > CENTER_PX) {
          wrong.push(
            `1440 px (held Active): Downloads empty message sits ${tenths(offCenter)} px off center`
          );
        }
      } finally {
        await ctxHeld.close();
      }

      // Loading state: Downloads loading well fills its card at every width.
      for (const width of WIDTHS) {
        const { context: ctxLoad, page: pageLoad } = await openEmptyDashboard(browser, width, {
          held: true
        });
        try {
          const read = await pageLoad.evaluate(emptyWell, { card: CARD, empty: SKELETON });
          const model = await pageLoad.evaluate((selector) => {
            const box = globalThis.document.querySelector(selector)?.getBoundingClientRect();
            return box && box.height > 0 ? { height: box.height } : null;
          }, MODEL_CARD);
          assert.ok(model, `${width} px (loading): the Service Analytics card was not drawn`);
          const modelHeight = model.height;
          assert.ok(read, `${width} px (loading): Downloads drew no loading skeleton`);
          if (read.space > SLACK_PX) {
            wrong.push(
              `${width} px (loading): Downloads leaves ${tenths(read.space)} px under its loading well`
            );
          }
          if (width >= 1024 && Math.abs(read.panel.height - modelHeight) > CENTER_PX) {
            wrong.push(
              `${width} px (loading): frames differ (${tenths(read.panel.height)} vs ${tenths(modelHeight)} px)`
            );
          }
        } finally {
          await ctxLoad.close();
        }
      }

      assert.deepEqual(
        wrong,
        [],
        `the Dashboard Downloads placeholder states did not fill their card:\n${wrong.join('\n')}`
      );
    })
);
