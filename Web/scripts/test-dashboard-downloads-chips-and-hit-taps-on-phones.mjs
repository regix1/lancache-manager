import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons } from './service-icons.mjs';
import {
  measureTaps,
  openTooltip,
  POPUP,
  showCardTab,
  touchBrowser,
  waitFor
} from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first), filled by the app's
// own Demo Mode, on a 390 px phone: with a Service and a Client filter set, each chip's clear takes
// a whole 44 px tap of its own; a touch tap anywhere in a finished row's hit cell shows the row's
// hit tooltip and the tooltip stays, while a tap on the row's figure still opens the Downloads page;
// and a running download's row (a live row on Recent, every row on Active) shows a hit tooltip on
// a tap of its hit cell too. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const PHONE = 390;
const CARD = '.recent-downloads-panel';
const CARD_GEAR = `${CARD} .rdl-header button[aria-expanded]`;
const ROWS = `${CARD} .rdl-row`;
// A finished row opens the Downloads page; a live or active row opens nothing.
const FINISHED_ROWS = `${ROWS}.rdl-row-clickable`;
const LIVE_ROWS = `${ROWS}:not(.rdl-row-clickable)`;
const HIT_BAR = '.rdl-row-hit .hit-bar';
// The smallest tap a phone control takes (design floor, C549).
const TAP_FLOOR_PX = 44;
// How long a clicked tooltip takes to show, and how long a tapped tooltip must still be on screen
// after the tap.
const TOOLTIP_WAIT_MS = 800;
const TOOLTIP_STAYS_MS = 500;

/**
 * Runs in the page: in the first row matching `rows`, the center of its hit bar, a point in its
 * hit cell's column halfway between the row line's top and the bar, and the center of its figure;
 * `null` when no such row is drawn.
 */
const hitCellPoints = ({ rows, bar }) => {
  const row = globalThis.document.querySelector(rows);
  if (!row) return null;
  row.scrollIntoView({ block: 'center' });
  const strip = row.querySelector(bar).getBoundingClientRect();
  const cell = row.querySelector('.rdl-row-hit').getBoundingClientRect();
  const line = row.querySelector('.rdl-row-line').getBoundingClientRect();
  const figure = row.querySelector('.rdl-row-figure').getBoundingClientRect();
  return {
    bar: { x: strip.left + strip.width / 2, y: strip.top + strip.height / 2 },
    cell: { x: cell.left + cell.width / 2, y: (line.top + strip.top) / 2 },
    figure: { x: figure.left + figure.width / 2, y: figure.top + figure.height / 2 },
    stripHeight: Math.round(strip.height * 10) / 10
  };
};

test(
  "two filter chips on a phone's Dashboard Downloads card each take a whole 44 px tap on their own clear",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemo(browser, { width: PHONE });
      try {
        await dashboardServiceIcons(page);
        for (const key of [
          'dashboard.downloadsPanel.serviceLabel',
          'dashboard.downloadsPanel.clientLabel'
        ]) {
          await page.locator(CARD_GEAR).first().click();
          await page.locator(POPUP).and(page.locator(':not([data-closing])')).first().waitFor();
          const chips = page.locator(`${CARD} .rdl-filter-chips .ip-chip`);
          const chipsBefore = await chips.count();
          await page
            .locator(POPUP)
            .getByRole('group', { name: t(key), exact: true })
            .getByRole('button', { pressed: false })
            .first()
            .click();
          await waitFor(
            async () => (await chips.count()) > chipsBefore,
            `picking ${key} never drew its chip`
          );
          await page.evaluate(settle);
        }
        const clears = await measureTaps(page.locator(`${CARD} .rdl-filter-chips .ip-chip button`));
        assert.equal(clears.length, 2, `the card drew ${clears.length} chip clears, not two`);
        const short = clears
          .filter(({ taps }) => taps < TAP_FLOOR_PX)
          .map(
            ({ name, drawn, taps }) =>
              `"${name}" (drawn ${drawn} px) takes taps across ${taps} px, under ${TAP_FLOOR_PX}`
          );
        assert.deepEqual(
          short,
          [],
          `a chip's clear loses part of its tap to its neighbor:\n${short.join('\n')}`
        );
      } finally {
        await context.close();
      }
    })
);

test(
  "a touch tap anywhere in a finished row's hit cell shows its tooltip, which stays, and the row's figure still opens the Downloads page",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const spot of ['bar', 'cell', 'figure']) {
        const { context, page } = await openDemo(touchBrowser(browser), { width: PHONE });
        try {
          await dashboardServiceIcons(page);
          const points = await page.evaluate(hitCellPoints, { rows: FINISHED_ROWS, bar: HIT_BAR });
          assert.ok(points, 'the card drew no finished row with a hit bar');
          await page.evaluate(settle);
          await page.touchscreen.tap(points[spot].x, points[spot].y);
          if (spot === 'figure') {
            await page.locator(CARD).waitFor({ state: 'detached' });
          } else {
            await page
              .locator('.tooltip-edge, .tooltip-overlay')
              .locator('visible=true')
              .first()
              .waitFor();
          }
          await page.waitForTimeout(TOOLTIP_STAYS_MS);
          const cardStays = await page.locator(CARD).isVisible();
          if (spot === 'figure') {
            if (cardStays) wrong.push("a tap on the row's figure did not open the Downloads page");
            continue;
          }
          const where =
            spot === 'bar'
              ? `a tap on the ${points.stripHeight} px hit bar`
              : 'a tap in the hit cell beside the bar';
          if (!cardStays) {
            wrong.push(`${where} left the Dashboard for the Downloads page`);
            continue;
          }
          if ((await page.evaluate(openTooltip, CARD)) === null) {
            wrong.push(`${where}: no hit tooltip is on screen ${TOOLTIP_STAYS_MS} ms later`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `a phone tap on a row's hit cell does not keep its tooltip:\n${wrong.join('\n')}`
      );
    })
);

test(
  'a running download on the phone Dashboard Downloads card, live on Recent or on Active, shows a hit tooltip on a tap of its hit cell',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const tab of ['dashboard.downloadsPanel.recent', 'dashboard.downloadsPanel.active']) {
        const { context, page } = await openDemo(browser, { width: PHONE });
        try {
          await dashboardServiceIcons(page);
          await showCardTab(page, CARD, tab);
          const rows = tab.endsWith('recent') ? LIVE_ROWS : ROWS;
          // The row's hit cell, the column a person taps, whatever trigger the cell draws inside.
          const cell = page.locator(rows).locator('.rdl-row-hit');
          assert.ok((await cell.count()) > 0, `the ${t(tab)} tab drew no running row`);
          await cell.first().scrollIntoViewIfNeeded();
          await cell.first().click();
          await page
            .locator('.tooltip-edge, .tooltip-overlay')
            .locator('visible=true')
            .first()
            .waitFor();
          await page.waitForTimeout(TOOLTIP_WAIT_MS);
          await page.evaluate(settle);
          if (!(await page.locator(CARD).isVisible())) {
            wrong.push(`${t(tab)}: a tap on a running row's hit cell left the Dashboard`);
            continue;
          }
          if ((await page.evaluate(openTooltip, CARD)) === null) {
            wrong.push(`${t(tab)}: a tap on a running row's hit cell shows no hit tooltip`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `a running download's hit rate shows nowhere on a phone:\n${wrong.join('\n')}`
      );
    })
);
