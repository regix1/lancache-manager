import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDemo } from './downloads-demo.mjs';
import { resize, showCardTab, showTab } from './tab-page.mjs';
import { declaredValue, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first), filled by the app's
// own Demo Mode, at 1440, 1024 and 390 px with the detailed view on and off, read beside the
// Dashboard's other cards with rows (the Service Analytics legend and Top Clients) in the same
// page. The Downloads rows, on the Recent and the Active tab, draw no text larger than those cards
// draw for their row names, and their smaller text no larger than those cards' smaller row text;
// each figure (hit percent, size, size on disk) keeps one left or one right edge from row to row;
// and at 390 px no row text is cut or runs out of its row, except a long name that ends in an
// ellipsis with a hover tooltip holding the whole name. Each row's details are checked in
// test-dashboard-downloads-rows-keep-every-detail.mjs. Runs only with PLAYWRIGHT_PATH set.

const WIDTHS = [1440, 1024, 390];
const PHONE_WIDTH = 390;
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;
// The rows of the Dashboard's other cards: the Service Analytics legend and the Top Clients table.
const OTHER_ROWS = {
  'Service Analytics': '.service-chart-panel .legend-item',
  'Top Clients': '.top-clients-table tbody tr'
};
// How long the card's reads and its first draw take before it is read.
const DRAW_WAIT_MS = 1500;
const TAB_WAIT_MS = 800;
// Two edges within a pixel of each other are one edge (text boxes land on fractional pixels).
const EDGE_SLACK_PX = 1;

// What each figure reads like in English, so a row's piece can be named.
const HIT = /^\d+(\.\d+)?% hit$/;
const AMOUNT = /^\d[\d.,]*\s?(B|KB|MB|GB|TB|PB|b\/s|Kb\/s|Mb\/s|Gb\/s|bps|Kbps|Mbps|Gbps)$/;
const ON_DISK = /on disk$/;

/**
 * Runs in the page. For `rows` (a selector, or the Downloads card's outermost rows when it is the
 * card's own selector), each row's drawn text: per piece its text, font size, box and whether its
 * own box cuts it; per figure kind the box of the first drawn element whose whole text is that
 * figure; and the row's box.
 */
const readRows = ([selector, card, kinds]) => {
  const document = globalThis.document;
  const matchers = Object.fromEntries(
    Object.entries(kinds).map(([kind, source]) => [kind, new RegExp(source)])
  );
  const boxOf = (node) => {
    const range = document.createRange();
    range.selectNodeContents(node);
    return range.getBoundingClientRect();
  };
  const drawn = (box) => box.width > 0 && box.height > 0;
  const shown = (element) =>
    element.getClientRects().length > 0 &&
    globalThis.getComputedStyle(element).visibility !== 'hidden';
  const rowsOf = () => {
    if (selector !== card) return [...document.querySelectorAll(selector)];
    const element = document.querySelector(card);
    if (!element) return [];
    return [...element.querySelectorAll('[role="button"], .rdl-row')].filter(
      (row) =>
        drawn(row.getBoundingClientRect()) &&
        !row.parentElement.closest('.rdl-row, [role="button"]')
    );
  };
  return rowsOf()
    .filter((row) => drawn(row.getBoundingClientRect()))
    .map((row) => {
      const pieces = [];
      const pieceNodes = [];
      const walker = document.createTreeWalker(row, globalThis.NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        pieceNodes.push(node);
        const text = node.textContent.trim();
        const parent = node.parentElement;
        const box = boxOf(node);
        if (!text || !drawn(box) || !shown(parent)) continue;
        const style = globalThis.getComputedStyle(parent);
        pieces.push({
          text,
          size: parseFloat(style.fontSize),
          left: box.left,
          right: box.right,
          cut: style.overflowX !== 'visible' && parent.scrollWidth > parent.clientWidth + 1,
          // Ends in an ellipsis inside a hover tooltip of the row, which shows the whole text.
          tipped:
            style.textOverflow === 'ellipsis' && row.contains(parent.closest('[data-tooltip]'))
        });
      }
      const figures = {};
      for (const [kind, matcher] of Object.entries(matchers)) {
        const reads = (node) => matcher.test(node.textContent.trim());
        // A piece of text that is the whole figure, else the innermost element that reads it, so a
        // wrapper around a hidden copy of it (the hit bar's tooltip trigger on a phone) is never
        // taken for it.
        const piece = pieceNodes.find(
          (node) => reads(node) && shown(node.parentElement) && drawn(boxOf(node))
        );
        const element =
          piece ??
          [...row.querySelectorAll('*')].find(
            (candidate) =>
              reads(candidate) &&
              ![...candidate.children].some(reads) &&
              shown(candidate) &&
              drawn(boxOf(candidate))
          );
        if (element) {
          const box = boxOf(element);
          figures[kind] = { left: box.left, right: box.right };
        }
      }
      const box = row.getBoundingClientRect();
      return { pieces, figures, left: box.left, right: box.right };
    });
};

// The figures whose edges must line up down a list, as patterns the page can build.
const FIGURE_KINDS = { hit: HIT.source, size: AMOUNT.source, disk: ON_DISK.source };

/** The largest text size in `rows` and the largest size below it, or undefined when none. */
const tiers = (rows) => {
  const sizes = [...new Set(rows.flatMap(({ pieces }) => pieces.map(({ size }) => size)))].sort(
    (first, second) => second - first
  );
  return { top: sizes[0], next: sizes[1] };
};

/** The other cards' row scale: the smallest of their row name sizes and of their smaller text. */
const otherScale = (cards) => {
  const names = [];
  const smaller = [];
  for (const rows of Object.values(cards)) {
    if (rows.length === 0) continue;
    const name = Math.max(...rows.map(({ pieces }) => pieces[0].size));
    names.push(name);
    const below = rows.flatMap(({ pieces }) =>
      pieces.map(({ size }) => size).filter((size) => size < name)
    );
    if (below.length > 0) smaller.push(Math.max(...below));
  }
  return { name: Math.min(...names), smaller: Math.min(...smaller) };
};

/** Each figure kind that does not keep one left or one right edge down `rows`, with its edges. */
const strayFigures = (rows) =>
  Object.keys(FIGURE_KINDS).flatMap((kind) => {
    const boxes = rows.map(({ figures }) => figures[kind]).filter(Boolean);
    if (boxes.length < 2) return [];
    const spread = (side) =>
      Math.max(...boxes.map((box) => box[side])) - Math.min(...boxes.map((box) => box[side]));
    if (spread('left') <= EDGE_SLACK_PX || spread('right') <= EDGE_SLACK_PX) return [];
    const edges = boxes.map((box) => `${Math.round(box.left)}-${Math.round(box.right)}`);
    return [`the ${kind} figures share no edge (${edges.join(', ')})`];
  });

/**
 * The pieces of `rows` that are cut by their own box or run out of their row. A row's name (its
 * first piece) may end in an ellipsis when its hover tooltip shows the whole name; every other
 * piece is read whole.
 */
const cutPieces = (rows) =>
  rows.flatMap(({ pieces, left, right }) =>
    pieces
      .filter(
        (piece, index) =>
          !(index === 0 && piece.tipped) &&
          (piece.cut || piece.left < left - EDGE_SLACK_PX || piece.right > right + EDGE_SLACK_PX)
      )
      .map(({ text }) => text)
  );

/**
 * Opens the built app at `width` with Demo Mode on and the Downloads card's detailed view stored
 * as `detailed`, then shows the Dashboard with its Downloads rows drawn.
 */
const openDashboard = async (browser, width, detailed) => {
  const opened = await openDemo(browser, { width });
  await opened.page.evaluate(
    ([key, value]) => globalThis.localStorage.setItem(key, value),
    [DETAILED_KEY, String(detailed)]
  );
  assert.ok(
    await showTab(
      opened.page,
      'dashboard',
      async () => (await opened.page.locator(`${CARD} [role="button"]`).count()) > 0
    ),
    `${width} px: the Dashboard never drew the Downloads rows`
  );
  await resize(opened.page, width);
  await opened.page
    .locator(`${OTHER_ROWS['Service Analytics']}, ${OTHER_ROWS['Top Clients']}`)
    .first()
    .waitFor({ state: 'visible' });
  await opened.page.waitForTimeout(DRAW_WAIT_MS);
  await opened.page.evaluate(settle);
  return opened;
};

/** Everything wrong with the Downloads rows of one tab, measured against the other cards. */
const tabFaults = ({ where, rows, scale, width }) => {
  const wrong = [];
  const own = tiers(rows);
  if (own.top > scale.name) {
    wrong.push(
      `${where}: the rows draw text at ${own.top}px, larger than the ${scale.name}px the other cards draw for their row names`
    );
  }
  if (own.next > scale.smaller) {
    wrong.push(
      `${where}: the rows' smaller text is ${own.next}px, larger than the ${scale.smaller}px of the other cards' smaller row text`
    );
  }
  for (const stray of strayFigures(rows)) wrong.push(`${where}: ${stray}`);
  if (width === PHONE_WIDTH) {
    const cut = cutPieces(rows);
    if (cut.length > 0) wrong.push(`${where}: cut or out of its row: ${cut.join(' | ')}`);
  }
  return wrong;
};

test(
  "the Dashboard Downloads rows read on the other cards' row scale with their figures in columns",
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        for (const detailed of [true, false]) {
          const where = `${width} px, ${detailed ? 'detailed' : 'simple'} view`;
          const { context, page } = await openDashboard(browser, width, detailed);
          try {
            const cards = {};
            for (const [name, selector] of Object.entries(OTHER_ROWS)) {
              cards[name] = await page.evaluate(readRows, [selector, CARD, {}]);
            }
            assert.ok(
              Object.values(cards).some((rows) => rows.length > 0),
              `${where}: no other Dashboard card drew a row to compare with`
            );
            const scale = otherScale(cards);
            const recent = await page.evaluate(readRows, [CARD, CARD, FIGURE_KINDS]);
            assert.ok(recent.length > 1, `${where}: the Recent tab drew fewer than two rows`);
            wrong.push(...tabFaults({ where: `${where}, Recent tab`, rows: recent, scale, width }));
            await showCardTab(page, CARD, 'dashboard.downloadsPanel.active');
            await page
              .locator(`${CARD} .rdl-row:not([aria-hidden="true"]) .rdl-row-counts span`)
              .filter({ hasText: /^\d+ req$/ })
              .first()
              .waitFor({ state: 'visible' });
            await page.waitForTimeout(TAB_WAIT_MS);
            await page.evaluate(settle);
            const active = await page.evaluate(readRows, [CARD, CARD, FIGURE_KINDS]);
            assert.ok(active.length > 0, `${where}: the Active tab drew no row`);
            wrong.push(...tabFaults({ where: `${where}, Active tab`, rows: active, scale, width }));
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's rows read larger or less orderly than the other cards' rows:\n${wrong.join('\n')}`
      );
    })
);
