import assert from 'node:assert/strict';
import test from 'node:test';
import { makeBaseStub } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// The Dashboard of the built app (run `npm run build` first) while an event starts and then ends.
// The event frame appears around the page and goes again, but the page under it stays the same
// page: the Service Analytics and Downloads cards keep their elements, so a menu open in a card,
// its chosen view and its loaded data stay. Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 60000 };
const CARDS = ['.service-chart-panel', '.recent-downloads-panel'];
const HOUR_MS = 60 * 60 * 1000;

test(
  'the Dashboard cards keep their elements while an event starts and ends',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const now = Date.now();
      const lanParty = {
        id: 7,
        name: 'LAN party',
        description: '',
        startTimeUtc: new Date(now - HOUR_MS).toISOString(),
        endTimeUtc: new Date(now + HOUR_MS).toISOString(),
        colorIndex: 2,
        createdAtUtc: new Date(now - 2 * HOUR_MS).toISOString()
      };
      const answers = { ...makeBaseStub([]), '/api/events': [], '/api/events/active': [] };
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(answers),
        tab: 'dashboard',
        shown: CARDS[1]
      });
      try {
        await hub.handshakesReach(1);
        const cards = await Promise.all(
          CARDS.map((selector) => page.locator(selector).first().elementHandle())
        );
        const kept = () =>
          Promise.all(cards.map((card) => card.evaluate((node) => node.isConnected)));
        assert.deepEqual(await kept(), [true, true], 'both cards are on the page before the event');

        // Another admin creates an event that is already running.
        answers['/api/events'] = [lanParty];
        answers['/api/events/active'] = [lanParty];
        hub.send('EventCreated', lanParty);
        await page.locator('.event-frame-bar').first().waitFor({ state: 'visible' });
        await page.evaluate(settle);
        assert.deepEqual(
          await kept(),
          [true, true],
          'when the event started, the Service Analytics and Downloads cards were replaced by new elements'
        );

        // The event is deleted, so no event is running.
        answers['/api/events'] = [];
        answers['/api/events/active'] = [];
        hub.send('EventDeleted', { id: lanParty.id });
        await page.locator('.event-frame-bar').first().waitFor({ state: 'detached' });
        await page.evaluate(settle);
        assert.deepEqual(
          await kept(),
          [true, true],
          'when the event ended, the Service Analytics and Downloads cards were replaced by new elements'
        );
      } finally {
        await context.close();
      }
    })
);
