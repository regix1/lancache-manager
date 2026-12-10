import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as DOWNLOADS_CARD } from './downloads-demo.mjs';
import { buildBatch, openEmptyDashboard, openWithBatch } from './live-refetch-harness.mjs';
import {
  LIVE,
  MARK,
  PIECES,
  base,
  leastRoom,
  loadedBatch,
  reach,
  readLoaded,
  readLoading,
  under
} from './loading-pieces-harness.mjs';
import { BODY, CARD as ANALYTICS_CARD, legendRows } from './service-analytics-page.mjs';
import { resize } from './tab-page.mjs';
import { declaredValue, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard's analytics row (Service Analytics beside Recent Downloads) in the built app (run
// `npm run build` first), read with `getBoundingClientRect()` at 320, 390, 1024 and 1440 px:
// - side by side, both cards' inner wells start on one line;
// - the Service Analytics tabs keep their 1440 px spacing or give way to the dropdown, and never clip;
// - at every width a Service Distribution name never breaks inside a word, and a Downloads row
//   name shows at least its first word whole;
// - while the Recent tab loads, the Downloads card is as tall as once its five rows load;
// - in the detailed view, the placeholder rows keep the room from the well's edges that the loaded
//   rows keep.
// Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 240000 };
const WIDTHS = [320, 390, 1024, 1440];
// Below 1024 px the two cards stack, so their wells are not on one line.
const SIDE_BY_SIDE = new Set([1024, 1440]);
// Rounding room for an edge, a gap or a height read in tenths of a px.
const READ_SLACK_PX = 2;
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;

/** Runs in the page: the top of each card's first inner well, null when a card draws none. */
const wellTops = ({ analyticsCard, downloadsCard }) =>
  [analyticsCard, downloadsCard].map((card) => {
    const well = globalThis.document.querySelector(`${card} .dash-well`);
    return well ? Math.round(well.getBoundingClientRect().top * 10) / 10 : null;
  });

/**
 * Runs in the page: the Service Analytics tab strip's label gaps, whether its last tab fits inside
 * `.service-analytics-controls`, and whether the view dropdown is drawn instead of the strip.
 */
const tabLabelGaps = (card) => {
  const doc = globalThis.document;
  const controls = doc.querySelector(`${card} .service-analytics-controls`);
  const controlsRight = controls ? Math.round(controls.getBoundingClientRect().right * 10) / 10 : 0;
  const select = doc.querySelector(`${card} .service-analytics-view-select`);
  const dropdownVisible = Boolean(select && select.getBoundingClientRect().width > 0);
  const tabs = [...doc.querySelectorAll(`${card} [role="radio"]`)].filter(
    (tab) => tab.getBoundingClientRect().width > 0
  );
  const ink = tabs.map((tab) => {
    const range = doc.createRange();
    range.selectNodeContents(tab);
    const rects = [...range.getClientRects()].filter((rect) => rect.width > 0);
    return {
      left: Math.min(...rects.map((rect) => rect.left)),
      right: Math.max(...rects.map((rect) => rect.right))
    };
  });
  const lastTabRight = tabs.length
    ? Math.round(tabs[tabs.length - 1].getBoundingClientRect().right * 10) / 10
    : 0;
  return {
    gaps: ink.slice(1).map((label, index) => Math.round((label.left - ink[index].right) * 10) / 10),
    lastTabRight,
    controlsRight,
    dropdownVisible
  };
};

/**
 * Runs in the page: each Downloads row name, how many px of it show, and how wide its first word
 * draws.
 */
const downloadNames = (card) =>
  [...globalThis.document.querySelectorAll(`${card} .rdl-name-text`)].map((name) => {
    const text = name.textContent;
    const firstWord = text.split(/\s/)[0];
    const range = globalThis.document.createRange();
    range.setStart(name.firstChild, 0);
    range.setEnd(name.firstChild, firstWord.length);
    return {
      text,
      shownPx: name.clientWidth,
      firstWordPx: Math.round(range.getBoundingClientRect().width * 10) / 10
    };
  });

/** Runs in the page: the Downloads card's drawn height. */
const downloadsCardHeight = (card) =>
  Math.round(globalThis.document.querySelector(card).getBoundingClientRect().height * 10) / 10;

/** The Dashboard with its batch held, on the Recent tab in the simple or the detailed view. */
const heldDashboard = (detailed) => ({
  tab: 'dashboard',
  stored: { ...LIVE, [DETAILED_KEY]: String(detailed) },
  stub: base(),
  hold: under('/api/dashboard/batch'),
  shown: `${DOWNLOADS_CARD} .recent-downloads-skeleton`
});

test(
  'side by side, the Service Analytics and Downloads wells start on one line',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const read = {};
      const opens = [
        ['empty', () => openEmptyDashboard(browser, 1440)],
        ['with rows', () => openWithBatch(browser, { batch: buildBatch() })]
      ];
      for (const [state, open] of opens) {
        const { context, page } = await open();
        try {
          for (const width of WIDTHS) {
            await resize(page, width);
            await page.evaluate(settle);
            assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
            read[`${state} at ${width} px`] = await page.evaluate(wellTops, {
              analyticsCard: ANALYTICS_CARD,
              downloadsCard: DOWNLOADS_CARD
            });
          }
        } finally {
          await context.close();
        }
      }
      // With rows at 1024 px the donut sits above the Service Analytics list, so its well starts
      // lower by design; at 1440 px the donut sits beside it.
      const compared = Object.entries(read).filter(
        ([where]) =>
          SIDE_BY_SIDE.has(Number(where.match(/(\d+) px/)[1])) && where !== 'with rows at 1024 px'
      );
      assert.ok(compared.length > 0, 'no side by side layout was read');
      const apart = compared.filter(
        ([, [analytics, downloads]]) =>
          analytics === null || downloads === null || Math.abs(downloads - analytics) > 1
      );
      assert.deepEqual(
        apart.map(([where, [analytics, downloads]]) => `${where}: ${analytics} / ${downloads}`),
        [],
        `the two wells start at different heights (Service Analytics / Downloads well top, px); ` +
          `every reading: ${JSON.stringify(read)}`
      );
    })
);

test(
  'the Service Analytics tabs keep their 1440 px spacing or give way to the dropdown, and never clip',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openWithBatch(browser, { batch: buildBatch() });
      try {
        const read = {};
        for (const width of [...WIDTHS, 1180]) {
          await resize(page, width);
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
          read[width] = await page.evaluate(tabLabelGaps, ANALYTICS_CARD);
        }
        assert.equal(read[1440].gaps.length, 4, 'the five tabs are drawn at 1440 px');
        assert.equal(read[1180].gaps.length, 4, 'the five tabs are drawn at 1180 px');
        const wide = Math.min(...read[1440].gaps);
        const wrong = [];
        for (const width of [1024, 1180, 1440]) {
          const entry = read[width];
          if (entry.gaps.length === 0) {
            if (!entry.dropdownVisible) {
              wrong.push(`${width} px: neither the tab strip nor the view dropdown is visible`);
            }
            continue;
          }
          if (Math.min(...entry.gaps) < wide - READ_SLACK_PX) {
            wrong.push(
              `${width} px: tab labels sit ${entry.gaps.join(', ')} px apart where 1440 px keeps ` +
                `${read[1440].gaps.join(', ')} px`
            );
          }
          if (entry.lastTabRight > entry.controlsRight + 1) {
            wrong.push(
              `${width} px: last tab right (${entry.lastTabRight} px) clips past controls right ` +
                `(${entry.controlsRight} px)`
            );
          }
        }
        assert.deepEqual(wrong, [], 'Service Analytics tabs crowd or clip past their controls box');
      } finally {
        await context.close();
      }
    })
);

test(
  'at every width no Service Distribution name breaks inside a word and each Downloads name shows its first word whole',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openWithBatch(browser, { width, batch: buildBatch() });
        try {
          await resize(page, width);
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
          const { rows } = await page.evaluate(legendRows, { body: BODY });
          const names = await page.evaluate(downloadNames, DOWNLOADS_CARD);
          assert.ok(rows.length > 0 && names.length > 0, `${width} px: both lists drawn`);
          for (const row of rows.filter(({ cut }) => cut)) {
            wrong.push(`${width} px: Service Distribution "${row.name}" is cut or broken mid-word`);
          }
          // `clientWidth` rounds to a whole px, so a fitting word may read up to 1 px wider.
          const cut = names.filter(({ shownPx, firstWordPx }) => shownPx + 1 < firstWordPx);
          for (const name of cut) {
            wrong.push(
              `${width} px: Downloads "${name.text}" shows ${name.shownPx} px of a first word ` +
                `${name.firstWordPx} px wide`
            );
          }
          if (width === 320) {
            const tap = await page.evaluate((card) => {
              const trigger = globalThis.document.querySelector(
                `${card} .rdl-row-hit-narrow .rdl-hit-trigger`
              );
              if (!trigger) return null;
              trigger.scrollIntoView({ block: 'center', inline: 'nearest' });
              const box = trigger.getBoundingClientRect();
              const cx = box.left + box.width / 2;
              const cy = box.top + box.height / 2;
              const lands = (x, y) => {
                const hit = globalThis.document.elementFromPoint(x, y);
                return hit !== null && (hit === trigger || trigger.contains(hit));
              };
              let left = cx;
              while (left > cx - 40 && lands(left - 0.5, cy)) left -= 0.5;
              let right = cx;
              while (right < cx + 40 && lands(right + 0.5, cy)) right += 0.5;
              let top = cy;
              while (top > cy - 40 && lands(cx, top - 0.5)) top -= 0.5;
              let bottom = cy;
              while (bottom < cy + 40 && lands(cx, bottom + 0.5)) bottom += 0.5;
              return {
                width: Math.round((right - left + 0.5) * 10) / 10,
                height: Math.round((bottom - top + 0.5) * 10) / 10
              };
            }, DOWNLOADS_CARD);
            assert.ok(tap, `${width} px: narrow hit tooltip trigger is drawn`);
            if (tap.width < 44 || tap.height < 44) {
              wrong.push(
                `${width} px: narrow hit trigger tap box is ${tap.width} x ${tap.height} px, ` +
                  'needs at least 44 x 44 px'
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], 'names a reader cannot read');
    })
);

test(
  'while the Recent tab loads, the Downloads card is as tall as once its rows load',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const opened = await reach(browser, heldDashboard(false), 1440);
      assert.ok(opened, 'the Recent tab placeholder rows never showed');
      const { context, page, held } = opened;
      try {
        const loading = {};
        for (const width of WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
          loading[width] = await page.evaluate(downloadsCardHeight, DOWNLOADS_CARD);
        }
        await held.release(loadedBatch());
        await page.locator(`${DOWNLOADS_CARD} .recent-downloads-skeleton`).waitFor({
          state: 'detached'
        });
        await page.locator(`${DOWNLOADS_CARD} .rdl-row`).first().waitFor({ state: 'visible' });
        await page.waitForTimeout(600);
        const loaded = {};
        for (const width of WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          loaded[width] = await page.evaluate(downloadsCardHeight, DOWNLOADS_CARD);
        }
        // At 1024 px the loaded card stretches to the taller Service Analytics card beside it, whose
        // donut sits above its list there, so only its own height is compared at the other widths.
        const shorter = WIDTHS.filter(
          (width) => width !== 1024 && loading[width] < loaded[width] - READ_SLACK_PX
        );
        assert.deepEqual(
          shorter.map(
            (width) => `${width} px: ${loading[width]} px loading, ${loaded[width]} px loaded`
          ),
          [],
          `the Downloads card grows when its rows load (loading ${JSON.stringify(loading)}, ` +
            `loaded ${JSON.stringify(loaded)})`
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'in the detailed view the placeholder rows keep the room from the well edges the loaded rows keep',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const opened = await reach(browser, heldDashboard(true), 1440);
      assert.ok(opened, 'the detailed view placeholder rows never showed');
      const { context, page, held } = opened;
      try {
        const loading = {};
        for (const width of [...WIDTHS, 1180]) {
          await resize(page, width);
          await page.evaluate(settle);
          const read = await page.evaluate(readLoading, {
            scope: `${DOWNLOADS_CARD} .recent-downloads-skeleton`,
            pieces: PIECES,
            mark: MARK,
            skip: '[data-none]'
          });
          assert.equal(read.innerWidth, width, 'viewport');
          loading[width] = read.boxes;
        }
        const ids = [...new Set(Object.values(loading).flatMap((boxes) => boxes.map((b) => b.id)))];
        assert.equal(ids.length, 1, `placeholder rows drawn in one well, found ${ids.join(', ')}`);
        await held.release(loadedBatch());
        await page.locator(`${DOWNLOADS_CARD} .recent-downloads-skeleton`).waitFor({
          state: 'detached'
        });
        await page.locator(`${DOWNLOADS_CARD} .rdl-row`).first().waitFor({ state: 'visible' });
        await page.waitForTimeout(600);
        const wrong = [];
        const read = {};
        for (const width of [...WIDTHS, 1180]) {
          await resize(page, width);
          await page.evaluate(settle);
          const loaded = (
            await page.evaluate(readLoaded, { ids, pieces: PIECES, mark: MARK, rows: null })
          )[ids[0]];
          assert.ok(loaded, `the well is still drawn once the rows load at ${width} px`);
          const room = {
            top: leastRoom(loading[width], 'top'),
            bottom: leastRoom(loading[width], 'bottom')
          };
          read[width] = { loading: room, loaded: loaded.content };
          for (const side of ['top', 'bottom']) {
            if (Math.abs(room[side] - loaded.content[side]) > READ_SLACK_PX) {
              wrong.push(
                `${width} px ${side}: placeholders ${room[side]} px, loaded rows ` +
                  `${loaded.content[side]} px`
              );
            }
          }
        }
        assert.deepEqual(
          wrong,
          [],
          `detailed view: the placeholder rows sit at another distance from the well's edge ` +
            `than the loaded rows (${JSON.stringify(read)})`
        );
      } finally {
        await context.close();
      }
    })
);
