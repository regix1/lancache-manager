import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab, showTab, waitFor, withLivingRoom } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

// Opening the Users page, and Management > Clients, from the Dashboard of the built app (run `npm
// run build` first) while the server answers slowly, in Chromium at 1440, 1024 and 390 px with
// motion allowed and reduced: from the first frame the page draws to the loaded page, no card,
// section, row or control already drawn changes its size or its place on screen. A placeholder
// may give way to content, but only where that content takes the placeholder's own box, so
// nothing around it moves. The one exception is the list: its first row holds the placeholder
// row's box, and rows added below it may make the list taller and push what is under it down
// (and, on a phone, the card and the page below it); everything above the list holds still. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 1024, 390];
const MOTIONS = ['no-preference', 'reduce'];
// Every server answer after the switch waits this long, and each later one a step longer, so the
// page's loads land one after another as they do on a slow server.
const SLOW_MS = 300;
const STEP_MS = 150;
// How long the page is watched after the switch, past the last slow answer.
const WATCH_MS = 3500;
// A box counts as moved when an edge shifts by more than this, in px.
const SAME_PX = 0.5;
// How many moved elements each run names before it only counts the rest.
const LISTED = 6;
// Each page's list: its section, and the rows list inside it. The list starts with one placeholder
// row and may add rows below it once it loads, since its length is not known before then.
const LIST_SECTION = '.split-view-list';
const LIST_ROWS = '.list-rows';
// At this width and below the page stacks, so the card and the page under the list may also grow
// by the added rows.
const STACKED_WIDTH = 390;
// What the page is watched for: cards, sections, rows and controls.
const WATCHED =
  'section, article, [class*="card"], [class*="pane"], [class*="split-view"], li, [role="listitem"], ' +
  '[class*="list-row"], button, input, select, textarea, [role="radio"], [role="switch"], ' +
  '[role="tab"], [role="combobox"], h1, h2, h3, h4, label';
const PAGES = [
  {
    name: 'the Users page',
    tab: 'users',
    stub: answers,
    stored: {},
    // The page has drawn once its own list region is on screen.
    drawn: '.split-view'
  },
  {
    name: 'Management > Clients',
    tab: 'management',
    stub: withLivingRoom,
    stored: { 'management-active-section': 'clients' },
    drawn: '.clients-split, main .pane-body'
  }
];

/**
 * A `server` handler for `stub` that, while `gate.slow` is set, holds every API read for `SLOW_MS`
 * plus `STEP_MS` for each read held before it.
 */
const slowServer = (stub, gate) => {
  const answer = server(stub);
  return async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (gate.slow && path.startsWith('/api/') && request.method() === 'GET') {
      gate.held += 1;
      const wait = SLOW_MS + gate.held * STEP_MS;
      await new Promise((resolve) => setTimeout(resolve, wait));
    }
    return answer(route);
  };
};

/**
 * Runs in the page: from now on, on every frame, records the box of each drawn element matching
 * `watched` inside `main` once `drawn` matches there, keeping for each element its first box and
 * every later frame where an edge of its box moved more than `samePx` from the frame before, into
 * `globalThis.loadWatch`. Two changes are let through, as rows added below the list's first row
 * cause them: a box holding the rows list growing taller in place, and a box that started at or
 * below the list's first row sliding straight down; inside the list's section always, and anywhere
 * on the page when `stacked`. The first row of the list is followed on its own, whichever element
 * draws it, and every frame its box differs from the first frame's is kept.
 */
const watchBoxes = ({ watched, drawn, samePx, section, rows, stacked }) => {
  const document = globalThis.document;
  const ids = new WeakMap();
  const seen = new Map();
  const state = {
    firstFrame: null,
    frames: 0,
    stopped: false,
    seen,
    listTop: null,
    firstRow: { first: null, changes: [] }
  };
  const same = (one, other, edges) =>
    edges.every((edge) => Math.abs(one[edge] - other[edge]) <= samePx);
  const rowBox = () => {
    const row = [...document.querySelectorAll(`${section} ${rows} > li`)].find(
      (item) => item.getBoundingClientRect().height > 0
    );
    if (!row) return null;
    const rect = row.getBoundingClientRect();
    return { x: rect.left, y: rect.top, width: rect.width, height: rect.height };
  };
  const letThrough = (element, record, box) => {
    if (!stacked && !element.closest(section)) return false;
    const holdsList = element.matches(rows) || element.querySelector(rows) !== null;
    if (
      holdsList &&
      same(box, record.last, ['x', 'y', 'width']) &&
      box.height >= record.last.height - samePx
    ) {
      return true;
    }
    return (
      state.listTop !== null &&
      record.firstBox.y >= state.listTop - samePx &&
      same(box, record.last, ['x', 'width', 'height']) &&
      box.y >= record.last.y - samePx
    );
  };
  const name = (element) => {
    const classes = (element.getAttribute('class') ?? '').split(/\s+/).filter(Boolean).slice(0, 3);
    const text = (element.getAttribute('aria-label') ?? element.textContent ?? '')
      .trim()
      .replace(/\s+/g, ' ')
      .slice(0, 30);
    return `${[element.tagName.toLowerCase(), ...classes].join('.')}${text ? ` "${text}"` : ''}`;
  };
  const start = globalThis.performance.now();
  const tick = () => {
    if (state.stopped) return;
    const main = document.querySelector('main');
    if (main && main.querySelector(drawn)) {
      const at = Math.round(globalThis.performance.now() - start);
      if (state.firstFrame === null) state.firstFrame = at;
      state.frames += 1;
      const row = rowBox();
      if (row) {
        if (state.firstRow.first === null) {
          state.firstRow.first = row;
          state.listTop = row.y;
        } else if (!same(row, state.firstRow.first, ['x', 'y', 'width', 'height'])) {
          state.firstRow.changes.push({ at, from: state.firstRow.first, to: row });
        }
      }
      for (const element of [main, ...main.querySelectorAll(watched)]) {
        const rect = element.getBoundingClientRect();
        if (rect.width === 0 || rect.height === 0) continue;
        if (!ids.has(element)) ids.set(element, seen.size + 1);
        const id = ids.get(element);
        const box = { x: rect.left, y: rect.top, width: rect.width, height: rect.height };
        const record = seen.get(id);
        if (!record) {
          seen.set(id, { name: name(element), first: at, firstBox: box, last: box, changes: [] });
        } else {
          const moved = !same(box, record.last, ['x', 'y', 'width', 'height']);
          if (moved && !letThrough(element, record, box)) {
            record.changes.push({ at, from: record.last, to: box });
          }
          record.last = box;
        }
      }
    }
    globalThis.requestAnimationFrame(tick);
  };
  globalThis.loadWatch = state;
  globalThis.requestAnimationFrame(tick);
};

/** Runs in the page: stops the watch and returns each element that moved or changed size. */
const stopWatch = () => {
  const state = globalThis.loadWatch;
  state.stopped = true;
  return {
    firstFrame: state.firstFrame,
    frames: state.frames,
    elements: state.seen.size,
    firstRow: state.firstRow,
    moved: [...state.seen.values()]
      .filter(({ changes }) => changes.length > 0)
      .map(({ name, changes }) => ({ name, first: changes[0], count: changes.length }))
  };
};

/** One line naming how `box` went from `from` to `to`. */
const shift = ({ at, from, to }) => {
  const parts = ['x', 'y', 'width', 'height']
    .filter((edge) => Math.abs(to[edge] - from[edge]) > SAME_PX)
    .map(
      (edge) => `${edge} ${Math.round(from[edge] * 10) / 10} to ${Math.round(to[edge] * 10) / 10}`
    );
  return `${parts.join(', ')} at ${at} ms`;
};

test(
  'the Users page and Management > Clients hold every card, row and control still from their first frame while a slow server answers',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let watched = 0;
      for (const view of PAGES) {
        for (const width of WIDTHS) {
          for (const motion of MOTIONS) {
            const where = `${view.name}, ${width} px, motion ${motion}`;
            const gate = { slow: false, held: 0 };
            const { context, page } = await openTab(browser, {
              width,
              language: 'en',
              stored: view.stored,
              route: slowServer(view.stub(), gate),
              tab: 'dashboard',
              shown: 'main'
            });
            try {
              await page.emulateMedia({ reducedMotion: motion });
              gate.slow = true;
              await page.evaluate(watchBoxes, {
                watched: WATCHED,
                drawn: view.drawn,
                samePx: SAME_PX,
                section: LIST_SECTION,
                rows: LIST_ROWS,
                stacked: width <= STACKED_WIDTH
              });
              await showTab(page, view.tab);
              await waitFor(
                () => page.evaluate(() => globalThis.loadWatch.firstFrame !== null),
                `${where}: the page never drew`
              );
              await page.waitForTimeout(WATCH_MS);
              const result = await page.evaluate(stopWatch);
              if (result.firstFrame === null) {
                wrong.push(`${where}: the page never drew`);
                continue;
              }
              watched += result.elements;
              if (result.firstRow.first === null) {
                wrong.push(`${where}: the list draws no row, placeholder or loaded`);
              } else if (result.firstRow.changes.length > 0) {
                wrong.push(
                  `${where}: the list's first row does not hold the placeholder row's box, first ${shift(result.firstRow.changes[0])}`
                );
              }
              for (const { name, first, count } of result.moved.slice(0, LISTED)) {
                wrong.push(`${where}: ${name} changes ${count} time(s), first ${shift(first)}`);
              }
              if (result.moved.length > LISTED) {
                wrong.push(
                  `${where}: and ${result.moved.length - LISTED} more of the ${result.elements} watched elements move or change size`
                );
              }
            } finally {
              await context.close();
            }
          }
        }
      }
      assert.ok(watched > 0, 'no card, row or control was watched on either page');
      assert.deepEqual(wrong, [], `the page shifts while it loads:\n${wrong.join('\n')}`);
    })
);
