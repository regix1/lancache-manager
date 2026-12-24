import assert from 'node:assert/strict';
import test from 'node:test';
import { NORMAL_ROWS, openDemo } from './downloads-demo.mjs';
import { CARD as ANALYTICS_CARD, showView } from './service-analytics-page.mjs';
import { resize, showing, showTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Dashboard of the built app (run `npm run build` first), filled by the app's own Demo Mode, at
// 1440 and 390 px: the data rows of the Service Analytics card (its service or game list and its
// Compare rows) and of the Downloads card sit in the same darker inner box the other Dashboard
// cards draw, with that box's fill, corner and padding; and the Downloads page draws its rows on
// the same surfaces as on 2026-12-01. The donut and the cards' controls are not asked to sit in it.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
// Each card's data rows, read on each view that draws them (`view` is a Service Analytics tab key).
const LISTS = [
  {
    name: 'Service Analytics service list',
    card: ANALYTICS_CARD,
    rows: '.legend-item',
    view: 'service'
  },
  {
    name: 'Service Analytics game list',
    card: ANALYTICS_CARD,
    rows: '.legend-item',
    view: 'games'
  },
  {
    name: 'Service Analytics Compare rows',
    card: ANALYTICS_CARD,
    rows: '.analytics-compare-row',
    view: 'hitRatio'
  },
  { name: 'Downloads card rows', card: '.recent-downloads-panel', rows: '.rdl-row' }
];
// The inner box the other Dashboard cards draw their content in.
const INNER_BOX = '.dash-well';
// The surfaces (fill | corner | left padding | top border) a Downloads page row and the boxes
// around it drew in the dark default theme, from the row outward, and the row's
// left and right edges, by width (390 px updated for the full width without the desktop scrollbar strip).
const DOWNLOADS_PAGE_BEFORE = {
  1440: {
    left: 109,
    right: 1321,
    surfaces: [
      'rgb(40, 54, 73)|12px|0px|1px',
      'rgba(0, 0, 0, 0)|12px|0px|2px',
      'rgb(17, 24, 39)|0px|0px|0px'
    ]
  },
  390: {
    left: 30,
    right: 360,
    surfaces: [
      'rgb(40, 54, 73)|12px|0px|1px',
      'rgba(0, 0, 0, 0)|12px|0px|2px',
      'rgb(17, 24, 39)|0px|0px|0px'
    ]
  }
};

/**
 * Runs in the page: the look (fill, corner, padding) of every inner box outside the two cards, and
 * for each drawn data row of `rows` in `card` the looks of the boxes around it inside the card.
 */
const innerBoxes = ({ cards, card, rows, innerBox }) => {
  const doc = globalThis.document;
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const lookOf = (element) => {
    const style = globalThis.getComputedStyle(element);
    return {
      fill: style.backgroundColor,
      corner: style.borderTopLeftRadius,
      padding: `${style.paddingTop} ${style.paddingLeft}`
    };
  };
  const inCards = (element) => cards.some((each) => element.closest(each) !== null);
  const reference = [...doc.querySelectorAll(innerBox)]
    .filter((element) => drawn(element) && !inCards(element))
    .map(lookOf);
  const panel = doc.querySelector(card);
  const found = panel ? [...panel.querySelectorAll(rows)].filter(drawn) : [];
  return {
    reference,
    rows: found.map((row) => {
      const around = [];
      for (let box = row.parentElement; box && box !== panel; box = box.parentElement) {
        around.push(lookOf(box));
      }
      return { text: row.textContent.trim().slice(0, 40), around };
    })
  };
};

/**
 * Runs in the page: the surfaces (fill | corner | left padding | top border) of the first drawn
 * Downloads page row and of each box around it that draws a fill or a border, and its edges.
 */
const rowSurfaces = ({ rows }) => {
  const row = [...globalThis.document.querySelectorAll(rows)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  const surfaces = [];
  for (let box = row; box && box !== globalThis.document.body; box = box.parentElement) {
    const style = globalThis.getComputedStyle(box);
    if (style.backgroundColor !== 'rgba(0, 0, 0, 0)' || style.borderTopWidth !== '0px') {
      surfaces.push(
        `${style.backgroundColor}|${style.borderTopLeftRadius}|${style.paddingLeft}|${style.borderTopWidth}`
      );
    }
  }
  const edges = row.getBoundingClientRect();
  return { left: Math.round(edges.left), right: Math.round(edges.right), surfaces };
};

test(
  'the Dashboard Service Analytics and Downloads data rows sit in the inner box the other cards use, and the Downloads page is unchanged',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const cards = [...new Set(LISTS.map(({ card }) => card))];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        try {
          assert.ok(
            await showTab(page, 'dashboard', showing(page, ANALYTICS_CARD)),
            `${width} px: the Dashboard never drew the Service Analytics card`
          );
          for (const list of LISTS) {
            if (list.view) await showView(page, list.view);
            await resize(page, width);
            const read = await page.evaluate(innerBoxes, {
              cards,
              card: list.card,
              rows: list.rows,
              innerBox: INNER_BOX
            });
            assert.ok(
              read.reference.length > 0,
              `${width} px: no other Dashboard card draws an inner box`
            );
            assert.ok(read.rows.length > 0, `${width} px: the ${list.name} show no row`);
            const fills = new Set(read.reference.map(({ fill }) => fill));
            const corners = new Set(read.reference.map(({ corner }) => corner));
            const paddings = new Set(read.reference.map(({ padding }) => padding));
            const loose = read.rows.filter(
              ({ around }) =>
                !around.some(
                  ({ fill, corner, padding }) =>
                    fills.has(fill) && corners.has(corner) && paddings.has(padding)
                )
            );
            if (loose.length > 0) {
              wrong.push(
                `${width} px: ${loose.length} of ${read.rows.length} ${list.name} (first "${loose[0].text}") sit outside a box filled ${[...fills].join(' or ')} with corner ${[...corners].join(' or ')} and padding ${[...paddings].join(' or ')}`
              );
            }
          }

          await showTab(page, 'downloads', showing(page, NORMAL_ROWS));
          await page.evaluate(settle);
          const downloadsPage = await page.evaluate(rowSurfaces, { rows: NORMAL_ROWS });
          assert.deepEqual(
            downloadsPage,
            DOWNLOADS_PAGE_BEFORE[width],
            `${width} px: the Downloads page draws its rows differently from before`
          );
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Dashboard cards leave data rows outside the inner box:\n${wrong.join('\n')}`
      );
    })
);
