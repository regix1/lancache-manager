import assert from 'node:assert/strict';
import test from 'node:test';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

/**
 * Management > Schedules > scheduled prefill table: while a container is starting its Container
 * cell shows a spinner where the other rows show a status dot, and its words still start at the
 * same left edge as every other row's words, so the column reads as one line.
 */

const START = '/api/system/prefill/persistent/start';
const answered = schedulesAnswers('dark-default');
// The table's actions are off for a configuration older than version 6.
const serve = server({
  ...answered,
  '/api/system/schedules/scheduledPrefill/config': {
    ...answered['/api/system/schedules/scheduledPrefill/config'],
    version: 6
  }
});

for (const width of [1440, 390, 320]) {
  test(
    `container words start at one left edge while a container is starting at ${width} px`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      await withBrowser(async (browser) => {
        const held = [];
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'schedules' },
          route: (request) => {
            const url = new URL(request.request().url());
            if (request.request().method() === 'POST' && url.pathname === START) {
              held.push(request);
              return undefined;
            }
            return serve(request);
          },
          tab: 'management',
          shown: '.scheduled-prefill-schedule-table__cell--container'
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          const start = page.locator(
            '.scheduled-prefill-platform--xbox .scheduled-prefill-schedule-table__cell--next button'
          );
          const sent = page.waitForRequest(
            (request) => request.method() === 'POST' && new URL(request.url()).pathname === START
          );
          await start.click();
          await sent;
          // The row's Start button stays off for as long as its start is in flight.
          await page.waitForFunction(
            (selector) => globalThis.document.querySelector(selector)?.disabled === true,
            '.scheduled-prefill-platform--xbox .scheduled-prefill-schedule-table__cell--next button'
          );
          const rows = await page.$$eval(
            '.scheduled-prefill-schedule-table__cell--container',
            (cells) =>
              cells.map((cell) => {
                const fact = cell.querySelector('.scheduled-prefill-schedule-table__fact');
                const words = [...(fact?.childNodes ?? [])]
                  .filter((node) => node.nodeType === 3 && node.textContent.trim() !== '')
                  .pop();
                const range = globalThis.document.createRange();
                if (words) range.selectNodeContents(words);
                return {
                  service: cell.parentElement?.className.split(' ').pop() ?? '',
                  words: words?.textContent ?? '',
                  left: words
                    ? Math.round(
                        range.getBoundingClientRect().left - cell.getBoundingClientRect().left
                      )
                    : Number.NaN
                };
              })
          );
          assert.equal(held.length, 1, 'the Start click did not reach the server once');
          assert.equal(rows.length, 5, 'the table did not draw one Container cell per service');
          const lefts = new Set(rows.map((row) => row.left));
          assert.equal(
            lefts.size,
            1,
            `container words start at different left edges: ${rows
              .map((row) => `${row.service} "${row.words}"=${row.left}px`)
              .join(', ')}`
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}
