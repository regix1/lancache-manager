import assert from 'node:assert/strict';
import test from 'node:test';
import { BODY, HEADER, legendRows, openDashboard, showView } from './service-analytics-page.mjs';
import { resize } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// The Service Analytics card on the Dashboard of the built app (run `npm run build` first), filled
// by the app's own Demo Mode, read whole at 1440 and 390 px: its view picker keeps one box on every
// view; the Games view colors the five largest games and folds the rest into one "Other" row whose
// names are not cut at 1440; every service shows one display name on every view; and the Compare
// view says what its percent is and shows every service with no inner scroll at 1440. Runs only
// with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
const GAMES_WIDTHS = [1440, 1280, 1180, 390];
const DESKTOP_GAMES_WIDTHS = new Set([1440, 1280, 1180]);
const TAB_KEYS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
// What draws the view picker: the tab strip, or on a phone its dropdown.
const VIEW_PICKER = '.segmented-control-button, .service-analytics-view-select';
// The games the Games view colors one by one; the rest share one row.
const COLORED_GAMES = 5;
// The display names of two service keys: one the capitalized key, one the store's two-word name.
const NAMED_SERVICES = { wsus: 'Wsus', epicgames: 'Epic Games' };
// How far two measures of one box may stray, in px.
const SAME_PX = 1;

/** Runs in the page: the box around every drawn part of the view picker. */
const pickerBox = ({ header, picker }) => {
  const boxes = [...globalThis.document.querySelectorAll(`${header} :is(${picker})`)]
    .map((element) => element.getBoundingClientRect())
    .filter((box) => box.width > 0 && box.height > 0);
  return boxes.length === 0
    ? null
    : {
        left: Math.round(Math.min(...boxes.map((box) => box.left))),
        right: Math.round(Math.max(...boxes.map((box) => box.right))),
        top: Math.round(Math.min(...boxes.map((box) => box.top))),
        height: Math.round(
          Math.max(...boxes.map((box) => box.bottom)) - Math.min(...boxes.map((box) => box.top))
        )
      };
};

/**
 * Runs in the page: the Compare view's service rows (`.analytics-compare-row` in its scroll box),
 * each row's text as a reader sees it and its percent's box; whether the
 * scroll box hides any of them; and the text drawn above the first row, outside the color key.
 */
const compareView = (body) => {
  const region = [...globalThis.document.querySelectorAll(body)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  const viewport = region.querySelector('.csb-viewport');
  const rows = [...viewport.querySelectorAll('.analytics-compare-row')];
  const leaves = (root) =>
    [...root.querySelectorAll('*')].filter((element) => {
      if (element.children.length > 0 || element.textContent.trim() === '') return false;
      const box = element.getBoundingClientRect();
      return box.width > 1 && box.height > 1;
    });
  const firstTop = rows[0]?.getBoundingClientRect().top ?? 0;
  const shown = viewport.getBoundingClientRect();
  return {
    rows: rows.map((row) => {
      const percent = leaves(row).find((leaf) => /\d\s*%/.test(leaf.textContent));
      const box = percent?.getBoundingClientRect();
      return {
        text: row.innerText.replace(/\s+/g, ' ').trim(),
        percent: box ? { left: box.left, right: box.right } : null,
        hidden: row.getBoundingClientRect().bottom > shown.bottom + 1
      };
    }),
    scrolls: viewport.scrollHeight > viewport.clientHeight + 1,
    labelsAbove: leaves(region)
      .filter(
        (leaf) =>
          !rows.some((row) => row.contains(leaf)) &&
          !leaf.parentElement.closest(':has(> .legend-dot), :has(> * > .legend-dot)') &&
          leaf.getBoundingClientRect().bottom <= firstTop + 1
      )
      .map((leaf) => {
        const box = leaf.getBoundingClientRect();
        return { text: leaf.innerText.trim(), left: box.left, right: box.right };
      })
  };
};

test(
  'the Service Analytics view picker keeps one box on every view at 1440 and 390 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const moved = [];
      const { context, page } = await openDashboard(browser);
      try {
        const first = {};
        for (const key of TAB_KEYS) {
          await showView(page, key);
          for (const width of WIDTHS) {
            await resize(page, width);
            const box = await page.evaluate(pickerBox, { header: HEADER, picker: VIEW_PICKER });
            assert.ok(box, `${width} px, ${key}: no view picker drawn`);
            first[width] ??= { key, box };
            const start = first[width];
            const strays = ['left', 'right', 'top', 'height'].filter(
              (side) => Math.abs(box[side] - start.box[side]) > SAME_PX
            );
            if (strays.length > 0) {
              moved.push(
                `${width} px: the picker spans ${box.left}..${box.right} on ${key}, ${start.box.left}..${start.box.right} on ${start.key}`
              );
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        moved,
        [],
        `the view picker changes shape on a view switch:\n${moved.join('\n')}`
      );
    })
);

test(
  'the Games view colors the five largest games, folds the rest into one Other row, and cuts or breaks no name at 1180, 1280 and 1440 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDashboard(browser);
      try {
        await showView(page, 'games');
        for (const width of GAMES_WIDTHS) {
          await resize(page, width);
          const { rows, otherFill } = await page.evaluate(legendRows, { body: BODY });
          assert.ok(
            rows.length > COLORED_GAMES,
            `${width} px: Demo Mode shows ${rows.length} games`
          );
          if (rows.length !== COLORED_GAMES + 1) {
            wrong.push(
              `${width} px: the Games legend lists ${rows.length} rows, not ${COLORED_GAMES} games and one Other row`
            );
          }
          const last = rows.at(-1);
          if (last.fill !== otherFill) {
            wrong.push(
              `${width} px: the last legend row is ${last.fill}, not the Other fill ${otherFill}`
            );
          }
          if (DESKTOP_GAMES_WIDTHS.has(width)) {
            for (const { name } of rows.slice(0, COLORED_GAMES).filter(({ cut }) => cut)) {
              wrong.push(`${width} px: the game name "${name}" is cut or broken mid-word`);
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(wrong, [], `the Games view does not read whole:\n${wrong.join('\n')}`);
    })
);

test(
  'every service shows one display name on the Services and Compare views',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDashboard(browser);
      let legend;
      let compare;
      try {
        await showView(page, 'service');
        legend = (await page.evaluate(legendRows, { body: BODY })).rows.map(({ name }) => name);
        await showView(page, 'hitRatio');
        compare = (await page.evaluate(compareView, BODY)).rows.map(({ text }) => text);
      } finally {
        await context.close();
      }
      assert.ok(legend.length > 0, 'the Services legend lists no service');
      // Each Compare row starts with its service's name; the legend row's name is the whole name.
      const unmatched = legend.filter((name) => !compare.some((row) => row.startsWith(`${name} `)));
      assert.deepEqual(
        unmatched,
        [],
        `the Services legend names a service differently from Compare (Compare rows: ${compare.join(' | ')})`
      );
      const keyOf = (name) => name.toLowerCase().replaceAll(' ', '');
      const misnamed = legend
        .filter((name) => NAMED_SERVICES[keyOf(name)] !== undefined)
        .filter((name) => name !== NAMED_SERVICES[keyOf(name)]);
      assert.deepEqual(misnamed, [], 'a service is not shown by its display name');
    })
);

test(
  'the Compare view says what its percent is and shows every service with no inner scroll at 1440 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDashboard(browser);
      try {
        await showView(page, 'hitRatio');
        for (const width of WIDTHS) {
          await resize(page, width);
          const { rows, scrolls, labelsAbove } = await page.evaluate(compareView, BODY);
          assert.ok(rows.length > 0, `${width} px: the Compare view lists no service`);
          if (width === 1440 && (scrolls || rows.some(({ hidden }) => hidden))) {
            wrong.push(
              `${width} px: ${rows.filter(({ hidden }) => hidden).length} of ${rows.length} services sit under an inner scroll`
            );
          }
          const percent = rows[0].percent;
          assert.ok(percent, `${width} px: the first Compare row draws no percent`);
          // Either the percent carries its word, or a column label stands over it.
          const worded = rows.every(({ text }) => /%\s*\p{L}/u.test(text));
          const labeled = labelsAbove.some(
            ({ text, left, right }) =>
              /\p{L}/u.test(text) && left < percent.right && right > percent.left
          );
          if (!worded && !labeled) {
            wrong.push(
              `${width} px: the percent "${rows[0].text}" carries no word and no column label`
            );
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(wrong, [], `the Compare view does not read whole:\n${wrong.join('\n')}`);
    })
);
