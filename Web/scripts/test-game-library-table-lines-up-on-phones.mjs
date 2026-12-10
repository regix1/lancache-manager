import assert from 'node:assert/strict';
import test from 'node:test';
import { openEpicLibrary, resize, touchBrowser, touchDrag } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Epic Game Library table can be wider than its box: always on a phone, and on a desktop once
// a column is dragged wider. Its rows then scroll sideways, and the header must move with them, so
// every label stays over its own column after a swipe, after the phone turns, and after a desktop
// sideways scroll. Below 1024 px the rows must also reach the table's right edge, since the list
// has no scroll rail there whose gutter would fill that room.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is ready.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const PHONE = 390;
const NARROW_PHONE = 320;
// The same phone turned sideways, and a window just past the 1024 px desktop layout.
const TURNED_PHONE = 844;
const NARROW_DESKTOP = 1100;
const DESKTOP = 1440;
// A finger moving 200 px to the left, which scrolls the rows toward their right-hand columns.
const SWIPE_LEFT_PX = -200;
// How far one drag of a column's resize handle widens it, and how far a sideways wheel turn moves.
const WIDEN_PX = 400;
const WHEEL_PX = 300;
// Rect edges are fractional after layout; anything under a pixel is the same line on screen.
const SAME_LINE_PX = 1;
// The row the checks read, one that sits inside the table's box at every width.
const ROW_INDEX = 2;

/** The box that scrolls the rows sideways. */
const sidewaysBoxOf = (page) => page.locator('.data-table-scroll-wrapper').first();

/** How far the rows can scroll sideways, and how far they are scrolled now. */
const sidewaysScroll = (page) =>
  sidewaysBoxOf(page).evaluate((el) => ({
    room: el.scrollWidth - el.clientWidth,
    left: el.scrollLeft
  }));

/** Swipes row `ROW_INDEX` to the left with one finger and returns how far the rows scrolled. */
const swipeRows = async (page, label) => {
  const row = page.locator('.data-table-row').nth(ROW_INDEX);
  await row.scrollIntoViewIfNeeded();
  const { room } = await sidewaysScroll(page);
  assert.ok(room > 0, `${label}: the rows must be wider than the screen (room ${room})`);
  // The row is wider than the screen, so the finger starts near the right of the box that shows
  // it, at the row's height.
  const shown = await sidewaysBoxOf(page).boundingBox();
  const box = await row.boundingBox();
  await touchDrag(
    page,
    Math.round(shown.x + shown.width - 40),
    Math.round(box.y + box.height / 2),
    0,
    SWIPE_LEFT_PX
  );
  await page.evaluate(settle);
  const { left } = await sidewaysScroll(page);
  assert.ok(left > 0, `${label}: the swipe must scroll the rows sideways`);
  return left;
};

/** Each header label with the left edge of its header cell and of the same column in `rowIndex`. */
const readColumnLines = (rowIndex) => {
  const table = globalThis.document.querySelector('.data-table');
  const headerCells = [...table.querySelectorAll('.data-table-header-cell')];
  const row = table.querySelectorAll('.data-table-row')[rowIndex];
  const rowCells = [...row.querySelectorAll('.data-table-cell')];
  return headerCells.map((cell, index) => ({
    label: [`column ${index + 1}`, cell.textContent.trim()].filter(Boolean).join(' '),
    headerLeft: cell.getBoundingClientRect().left,
    columnLeft: rowCells[index].getBoundingClientRect().left
  }));
};

/** Asserts every header cell starts where its column starts in row `ROW_INDEX`. */
const assertHeaderOverColumns = async (page, label) => {
  const { left } = await sidewaysScroll(page);
  const lines = await page.evaluate(readColumnLines, ROW_INDEX);
  assert.ok(lines.length > 0, `${label}: the header must draw its column labels`);
  for (const { label: column, headerLeft, columnLeft } of lines) {
    const offBy = Math.round(headerLeft - columnLeft);
    assert.ok(
      Math.abs(headerLeft - columnLeft) <= SAME_LINE_PX,
      `${label}: with the rows scrolled ${left} px sideways the ${column} header sits ${offBy} px from its column`
    );
  }
};

test(
  'the Game Library header stays over its columns after a sideways swipe at 390 and 320 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openEpicLibrary(touchBrowser(browser), width);
        try {
          await swipeRows(page, `@${width}`);
          await assertHeaderOverColumns(page, `@${width} after a swipe`);
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'the Game Library header stays over its columns when a swiped phone turns or the window widens',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openEpicLibrary(touchBrowser(browser), PHONE);
      try {
        await swipeRows(page, `@${PHONE}`);
        for (const width of [TURNED_PHONE, NARROW_DESKTOP]) {
          await resize(page, width);
          assert.equal(
            await page.evaluate(() => globalThis.innerWidth),
            width,
            `the page must be ${width} px wide`
          );
          await assertHeaderOverColumns(page, `swiped at ${PHONE} px, then resized to ${width} px`);
        }
      } finally {
        await context.close();
      }
    })
);

test(
  'the Game Library header stays over its columns after a column is widened and the rows scroll sideways at 1440 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openEpicLibrary(browser, DESKTOP);
      try {
        assert.equal(await page.evaluate(() => globalThis.innerWidth), DESKTOP);
        // Each drag widens the first column by `WIDEN_PX`; three are more than any 1440 px box.
        for (let drag = 0; drag < 3 && (await sidewaysScroll(page)).room <= 0; drag += 1) {
          const handle = page.locator('.data-table-header .data-table-resize-handle').first();
          await handle.scrollIntoViewIfNeeded();
          const box = await handle.boundingBox();
          const x = box.x + box.width / 2;
          const y = box.y + box.height / 2;
          await page.mouse.move(x, y);
          await page.mouse.down();
          await page.mouse.move(x + WIDEN_PX, y, { steps: 8 });
          await page.mouse.up();
          await page.evaluate(settle);
        }
        const { room } = await sidewaysScroll(page);
        assert.ok(room > 0, `@${DESKTOP}: the widened table must be wider than its box (${room})`);

        const row = page.locator('.data-table-row').nth(ROW_INDEX);
        await row.scrollIntoViewIfNeeded();
        const box = await row.boundingBox();
        const shown = await sidewaysBoxOf(page).boundingBox();
        await page.mouse.move(shown.x + shown.width / 2, box.y + box.height / 2);
        await page.mouse.wheel(WHEEL_PX, 0);
        await page.evaluate(settle);
        const { left } = await sidewaysScroll(page);
        assert.ok(left > 0, `@${DESKTOP}: the sideways wheel must scroll the rows`);
        await assertHeaderOverColumns(page, `@${DESKTOP} after a column was widened`);
      } finally {
        await context.close();
      }
    })
);

test(
  'the Game Library rows reach the right edge of the table at 390 and 320 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const width of [PHONE, NARROW_PHONE]) {
        const { context, page } = await openEpicLibrary(touchBrowser(browser), width);
        try {
          // The row itself runs past the screen inside the sideways scroll box, so its drawn right
          // edge is the nearest one any clipping box between it and the table cuts it at.
          const edges = await page.evaluate(() => {
            const table = globalThis.document.querySelector('.data-table');
            const striped = table.querySelector('.data-table-row:nth-child(even)');
            let rowRight = striped.getBoundingClientRect().right;
            for (let box = striped.parentElement; box !== table; box = box.parentElement) {
              if (globalThis.getComputedStyle(box).overflowX !== 'visible') {
                rowRight = Math.min(rowRight, box.getBoundingClientRect().right);
              }
            }
            return { tableRight: table.getBoundingClientRect().right, rowRight };
          });
          const gap = Math.round(edges.tableRight - edges.rowRight);
          assert.ok(
            Math.abs(edges.tableRight - edges.rowRight) <= SAME_LINE_PX,
            `@${width}: the striped rows stop ${gap} px before the table's right edge`
          );
        } finally {
          await context.close();
        }
      }
    })
);
