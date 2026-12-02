import assert from 'node:assert/strict';
import test from 'node:test';
import { LIVING_ROOM, openClients, pickRow, withLivingRoom } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on
// Management > Clients with a client picked. At 1024x900 the picked pane's Save bar ends inside
// the window at rest: a Save bar below the window lets a person who does not scroll leave thinking
// the change saved. At 1024x768 no card height fits both a client row and the Save bar under the
// header, so the client list keeps at least one row, a client can be picked, and one page scroll
// brings the Save bar and a client row into the window together. At 1280x800 and 1440x900 the Save
// bar keeps the box it had. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const translate = translator('en');

// The boxes the built app drew at these sizes before the 1024-1279 px height rule existed. That
// build put the bar's bottom at 1038 at 1024x900 and at 906 at 1024x768.
const UNCHANGED = {
  '1280x800': { left: 533, top: 705, width: 720, height: 73 },
  '1440x900': { left: 612, top: 805, width: 726, height: 73 }
};

// `rest`: the Save bar ends inside the window unscrolled. `scrolled`: the list keeps a row and the
// page scrolls to the Save bar. `unchanged`: the Save bar keeps its `UNCHANGED` box.
const sizes = [
  { width: 1024, height: 900, check: 'rest' },
  { width: 1024, height: 768, check: 'scrolled' },
  { width: 1280, height: 800, check: 'unchanged' },
  { width: 1440, height: 900, check: 'unchanged' }
];

// One client row's height in the list, the least room the list's row scroller keeps.
const ROW_HEIGHT = 56;

const halfPixel = (value) => Math.round(value * 2) / 2;

/** Runs in the page. The window's size and the visible Save bar's box, in CSS pixels. */
const saveBarBox = () => {
  const bar = [...globalThis.document.querySelectorAll('.split-view-detail .save-bar')].find(
    (element) => element.getClientRects().length > 0
  );
  const box = bar?.getBoundingClientRect();
  return {
    width: globalThis.innerWidth,
    height: globalThis.innerHeight,
    bar:
      box === undefined
        ? null
        : { left: box.left, top: box.top, width: box.width, height: box.height, bottom: box.bottom }
  };
};

/**
 * Runs in the page. The visible list's client row scroller and the boxes of the client rows that
 * are wholly inside it, in CSS pixels.
 */
const listRows = () => {
  const scroller = [...globalThis.document.querySelectorAll('.split-view-list-inner > .csb')].find(
    (element) => element.getClientRects().length > 0
  );
  if (scroller === undefined) return null;
  const room = scroller.getBoundingClientRect();
  const rows = [...scroller.querySelectorAll('li > button')]
    .map((row) => row.getBoundingClientRect())
    .filter((row) => row.top >= room.top - 0.5 && row.bottom <= room.bottom + 0.5)
    .map((row) => ({ top: row.top, bottom: row.bottom }));
  return { height: room.height, rows };
};

/** Whether the row of `nickname` in the visible list is the picked one. */
const isPicked = (page, nickname) =>
  page
    .locator('.split-view li > button')
    .filter({ has: page.getByText(nickname, { exact: true }) })
    .locator('visible=true')
    .first()
    .getAttribute('aria-current')
    .then((current) => current === 'true');

test(
  'the Clients Save bar ends inside the window at 1024 and keeps its box at 1280 and 1440',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const { width, height, check } of sizes) {
        const size = `${width}x${height}`;
        const { context, page } = await openClients(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(withLivingRoom())
        });
        try {
          // openClients opens 900 tall; the other heights are set here.
          if (height !== 900) {
            await page.setViewportSize({ width, height });
            await page.waitForFunction(
              ([w, h]) => globalThis.innerWidth === w && globalThis.innerHeight === h,
              [width, height]
            );
          }
          if (check === 'scrolled') {
            await page.evaluate(settle);
            const list = await page.evaluate(listRows);
            if (list === null) {
              wrong.push(`${size}: the client list draws no row scroller`);
            } else if (list.height < ROW_HEIGHT - 0.5) {
              wrong.push(
                `${size}: the client list's row scroller is ${list.height}px, under ${ROW_HEIGHT}px`
              );
            }
          }
          // Playwright refuses a click whose target another element covers, so a list with no
          // room for its rows fails here.
          await pickRow(page, translate, LIVING_ROOM);
          if (!(await isPicked(page, LIVING_ROOM))) {
            wrong.push(`${size}: a click on ${LIVING_ROOM} did not pick it`);
          }
          const scrolled = check === 'scrolled';
          await page.evaluate(
            (end) =>
              globalThis.scrollTo(0, end ? globalThis.document.documentElement.scrollHeight : 0),
            scrolled
          );
          await page.evaluate(settle);
          const measured = await page.evaluate(saveBarBox);
          assert.deepEqual([measured.width, measured.height], [width, height], `${size} window`);
          if (measured.bar === null) {
            wrong.push(`${size}: no Save bar is drawn`);
            continue;
          }
          if (check !== 'unchanged') {
            if (measured.bar.top < -0.5 || measured.bar.bottom > height + 0.5) {
              wrong.push(
                `${size}${scrolled ? ' scrolled to the end' : ''}: the Save bar spans ` +
                  `${measured.bar.top}..${measured.bar.bottom}, outside 0..${height}`
              );
            }
            if (scrolled) {
              const { rows } = await page.evaluate(listRows);
              if (!rows.some((row) => row.top >= -0.5 && row.bottom <= height + 0.5)) {
                wrong.push(`${size} scrolled to the end: no whole client row is inside the window`);
              }
            }
            continue;
          }
          const box = Object.fromEntries(
            ['left', 'top', 'width', 'height'].map((edge) => [edge, halfPixel(measured.bar[edge])])
          );
          const before = UNCHANGED[size];
          if (Object.keys(before).some((edge) => Math.abs(box[edge] - before[edge]) > 1)) {
            wrong.push(
              `${size}: the Save bar is ${JSON.stringify(box)}, was ${JSON.stringify(before)}`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], 'the Clients Save bar left the window or changed its wider box');
    })
);
