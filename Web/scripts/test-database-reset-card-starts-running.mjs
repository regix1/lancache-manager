import assert from 'node:assert/strict';
import test from 'node:test';
import { operationRunRow, server, settle, translator, withBrowser } from './transpile-module.mjs';
import { answers, openTab } from './tab-page.mjs';
import { dashboardBatch } from './live-refetch-harness.mjs';

// Opens the built app with a database reset run row as the server lists it right after the reset
// starts: `running`, 0 percent, its first stage key. The card draws the running look (the `info`
// status class, spinner, no clock, no Queued) from that first row on. Runs only with
// PLAYWRIGHT_PATH set.

const en = translator('en');

test(
  'a database reset card shows the running look from its first row',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const resetRun = operationRunRow('op-reset', {
        operationType: 'databaseReset',
        name: 'Database Reset',
        status: 'running',
        percentComplete: 0,
        message: 'signalr.dbReset.starting'
      });
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({
          ...answers(),
          '/api/system/schedules/notification-display-mode': { mode: 'full' },
          '/api/system/schedules': [],
          '/api/system/refresh-rate': { refreshRate: 'LIVE' },
          '/api/dashboard/batch': dashboardBatch(),
          '/api/operations/runs': { runs: [resetRun], revision: 999 }
        }),
        tab: 'dashboard',
        shown: 'header',
        fixedClock: true
      });
      try {
        // A run type with no card draws nothing, so a missing card fails on the count below.
        const cardsDrawn = page.locator('.notification-card');
        for (let waited = 0; (await cardsDrawn.count()) === 0 && waited < 5000; waited += 50) {
          await page.waitForTimeout(50);
        }
        await page.evaluate(settle);
        const cards = await page.$$eval('.notification-card', (found) =>
          found.map((card) => ({
            running: card.classList.contains('notification-status--info'),
            waiting: card.classList.contains('notification-status--waiting'),
            spinner: card.querySelector('.lucide-loader-circle') !== null,
            clock: card.querySelector('.lucide-clock') !== null,
            text: card.innerText
          }))
        );
        assert.equal(cards.length, 1, 'one card for the reset run');
        const [card] = cards;
        assert.equal(card.running, true, `the reset card has the running look: ${card.text}`);
        assert.equal(card.waiting, false, 'the reset card is not drawn as waiting');
        assert.equal(card.spinner, true, 'the reset card shows the spinner');
        assert.equal(card.clock, false, 'the reset card shows no clock');
        assert.ok(
          card.text.includes(en('signalr.dbReset.starting')),
          `the card is the database reset card: ${card.text}`
        );
        assert.doesNotMatch(card.text, /queued/i);
      } finally {
        await context.close();
      }
    });
  }
);
