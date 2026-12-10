import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as DOWNLOADS_CARD } from './downloads-demo.mjs';
import { adminAnswers, buildBatch, idleSpeeds } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Below 1024 px the Recent Downloads list grows with the page and never draws a scroll rail, so a
// row's content must sit as far from the well's right side as from its left side, with no empty
// strip kept for a rail that is not there.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is ready.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const PHONE = 390;
// Rect edges are fractional after layout; anything under a pixel is the same distance on screen.
const SAME_GAP_PX = 1;

test(
  'Recent Downloads rows sit as far from the right of their well as from its left at 390 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 1, downloadsCount: 2, gamesCount: 1 });
      const { context, page } = await openTab(browser, {
        width: PHONE,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': batch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': batch.detection
        }),
        tab: 'dashboard',
        shown: `${DOWNLOADS_CARD} .rdl-row`
      });
      try {
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), PHONE);
        const gaps = await page.evaluate((card) => {
          const well = globalThis.document.querySelector(`${card} .rdl-well`);
          const wellBox = well.getBoundingClientRect();
          // The well's inside edges, past its borders.
          const inside = {
            left: wellBox.left + well.clientLeft,
            right: wellBox.left + well.clientLeft + well.clientWidth
          };
          return [...well.querySelectorAll('.rdl-row')].map((row) => {
            const line = row.firstElementChild.getBoundingClientRect();
            return { left: line.left - inside.left, right: inside.right - line.right };
          });
        }, DOWNLOADS_CARD);
        assert.ok(gaps.length > 0, 'the list must draw its rows');
        gaps.forEach(({ left, right }, index) => {
          assert.ok(
            Math.abs(right - left) <= SAME_GAP_PX,
            `row ${index + 1}: its content sits ${Math.round(right)} px from the well's right side but ${Math.round(left)} px from its left side`
          );
        });
      } finally {
        await context.close();
      }
    })
);
