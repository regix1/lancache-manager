import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as DOWNLOADS_CARD } from './downloads-demo.mjs';
import {
  BELOW_SECTION,
  buildBatch,
  HELD_PROP,
  openWithBatch,
  readGeometry,
  ROW
} from './live-refetch-harness.mjs';
import { CARD as SERVICE_CARD } from './service-analytics-page.mjs';
import { showCardTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Dashboard's Service Analytics card in the built app (run `npm run build` first), opened on a
// short tab (one service) beside a short Recent Downloads list: on desktop, a click to the Games tab
// with twenty games moves the content below by at most 1 px and the taller games list scrolls
// inside the held card.

const SAME_PX = 1;
const GEOMETRY = {
  rowSel: ROW,
  serviceSel: SERVICE_CARD,
  downloadsSel: DOWNLOADS_CARD,
  belowSel: BELOW_SECTION,
  heldProp: HELD_PROP
};

test(
  'from a short Service Analytics tab, Games with twenty games holds the row and scrolls inside on desktop',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 1, downloadsCount: 1, gamesCount: 20 });
      for (const width of [1024, 1100, 1440]) {
        const { context, page } = await openWithBatch(browser, { width, batch });
        try {
          await page
            .locator(`${SERVICE_CARD} .legend-item`)
            .first()
            .waitFor({ state: 'attached', timeout: 5000 });
          await page.evaluate(settle);
          const start = await page.evaluate(readGeometry, GEOMETRY);
          assert.equal(start.innerWidth, width);
          assert.equal(start.heldValue, '', `${width}px: no held height before a tab click`);
          assert.equal(
            start.serviceList.itemCount,
            1,
            `${width}px: the start tab lists one service`
          );
          assert.equal(
            start.serviceList.scrolls,
            false,
            `${width}px: the one-service tab does not scroll`
          );

          await showCardTab(page, SERVICE_CARD, 'dashboard.serviceAnalytics.tabs.games');
          const games = await page.evaluate(readGeometry, GEOMETRY);
          // Games lists its top five and an Other row, so twenty games draw six rows.
          assert.equal(
            games.serviceList.itemCount,
            6,
            `${width}px: the Games tab lists five games and Other`
          );
          assert.ok(
            Math.abs(games.belowTop - start.belowTop) <= SAME_PX,
            `${width}px short Services -> long Games: content below moved from ${start.belowTop} to ${games.belowTop}`
          );
          assert.ok(
            games.serviceList.scrolls,
            `${width}px: the twenty games do not scroll inside the held card`
          );
        } finally {
          await context.close();
        }
      }
    });
  }
);
