import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { showTab, showing } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card in the built app (run `npm run build` first), filled by the app's
// own Demo Mode, at the widths where it sits beside the chart and where it stacks under it: where
// the rows overflow the list, a wheel over it moves the rows; no row is drawn below the card over
// what follows; and the scrollbar shows only beside a list that scrolls. Below 1024 px the card
// takes its rows' height, so nothing scrolls inside it there. Runs only with PLAYWRIGHT_PATH set.

const WIDTHS = [1440, 1023, 768, 390];
const CARD = '.recent-downloads-panel';

test(
  'the Dashboard Downloads list scrolls inside its card when its rows overflow and draws no row below it at every width',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const broken = [];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${CARD} .csb-viewport .rdl-row`)),
          `${width}: the Dashboard shows the Downloads card with rows`
        );
        await page.waitForTimeout(600);
        await page.evaluate(settle);
        await page.locator(CARD).evaluate((card) => card.scrollIntoView({ block: 'start' }));
        await page.evaluate(settle);

        const viewport = page.locator(`${CARD} .csb-viewport`).first();
        const viewportBox = await viewport.boundingBox();
        await page.mouse.move(
          viewportBox.x + viewportBox.width / 2,
          viewportBox.y + Math.min(viewportBox.height, 200) / 2
        );
        await page.mouse.wheel(0, 4000);
        await page.waitForTimeout(300);
        await page.evaluate(settle);

        const seen = await page.locator(CARD).evaluate((card) => {
          const cardBox = card.getBoundingClientRect();
          const scroller = card.querySelector('.csb');
          const view = scroller.querySelector(':scope > .csb-viewport');
          const rows = [...view.querySelectorAll('.rdl-row')];
          // A row is drawn outside the card when a point of it below the card's bottom edge is
          // what the page shows there.
          const paintedBelow = rows.filter((row) => {
            const box = row.getBoundingClientRect();
            if (box.bottom <= cardBox.bottom + 1) return false;
            const below = Math.max(box.top, cardBox.bottom);
            const y = below + (box.bottom - below) / 2;
            if (y >= globalThis.innerHeight) return false;
            const shown = globalThis.document.elementFromPoint(box.left + box.width / 2, y);
            return shown !== null && row.contains(shown);
          }).length;
          const thumb = scroller.querySelector('.csb-thumb');
          const lastRow = rows.at(-1).getBoundingClientRect();
          return {
            rowCount: rows.length,
            rowsHeight: lastRow.bottom - rows[0].getBoundingClientRect().top,
            frameHeight: scroller.getBoundingClientRect().height,
            scrolled: view.scrollTop,
            paintedBelow,
            viewBottom: view.getBoundingClientRect().bottom,
            cardBottom: cardBox.bottom,
            lastRowShown: lastRow.bottom <= view.getBoundingClientRect().bottom + 1,
            thumbShown: thumb !== null && thumb.getBoundingClientRect().height > 0,
            scrolls: view.scrollHeight > view.clientHeight + 1
          };
        });
        await context.close();

        assert.ok(seen.rowCount > 0, `${width}: the card lists no rows`);
        if (seen.rowsHeight > seen.frameHeight + 1 && seen.scrolled <= 0) {
          broken.push(
            `${width} px: the rows are ${Math.round(seen.rowsHeight)} px tall in a ${Math.round(seen.frameHeight)} px list and a wheel over them does not scroll it`
          );
        }
        if (seen.paintedBelow > 0) {
          broken.push(
            `${width} px: ${seen.paintedBelow} row(s) are drawn below the card's bottom edge over what follows`
          );
        }
        if (seen.viewBottom > seen.cardBottom + 1) {
          broken.push(
            `${width} px: the list ends ${Math.round(seen.viewBottom - seen.cardBottom)} px below the card`
          );
        }
        if (seen.scrolled > 0 && !seen.lastRowShown) {
          broken.push(`${width} px: scrolled to its end, the list still hides its last row`);
        }
        if (seen.thumbShown !== seen.scrolls) {
          broken.push(
            `${width} px: the scrollbar is ${seen.thumbShown ? 'drawn' : 'missing'} beside a list that ${seen.scrolls ? 'scrolls' : 'does not scroll'}`
          );
        }
      }
      assert.deepEqual(broken, [], broken.join('; '));
    })
);
