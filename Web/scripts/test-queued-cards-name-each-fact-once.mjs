import assert from 'node:assert/strict';
import test from 'node:test';
import { makeBaseStub } from './live-refetch-harness.mjs';
import { openTab, shownText } from './tab-page.mjs';
import { operationRunRow, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The notification bar of the built app (run `npm run build` first) with a Service Cache Removal of
// xboxlive and a Cache File Count of Counter-Strike 2 both queued. Each card names its operation
// once and its target once: a card that reads "SERVICE CACHE REMOVAL" over "Service Cache Removal
// (xboxlive): waiting..." says the same thing twice, and the count card repeated its name and
// target in its title, its message and its detail line. Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');

const queued = [
  {
    operationType: 'serviceRemoval',
    title: en('common.notifications.titles.serviceRemoval'),
    target: 'xboxlive',
    message: 'signalr.serviceRemove.starting.default'
  },
  {
    operationType: 'cacheFileCount',
    title: en('common.notifications.titles.cacheFileCount'),
    target: 'Counter-Strike 2',
    message: 'signalr.cacheFileCount.running'
  }
];

/** How many times `part` appears in `text`, ignoring case (card titles draw in capitals). */
const timesIn = (text, part) => text.toLowerCase().split(part.toLowerCase()).length - 1;

test('a queued card names its operation once and its target once', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const runs = queued.map(({ operationType, title, target, message }, index) =>
      operationRunRow(`op-queued-${index}`, {
        operationType,
        name: `${title} (${target})`,
        target,
        status: 'queued',
        percentComplete: 0,
        message
      })
    );
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      route: server(makeBaseStub(runs)),
      tab: 'dashboard',
      shown: '.notification-card',
      fixedClock: true
    });
    try {
      await page.evaluate(settle);
      const cards = await page.locator('.notification-card').all();
      const texts = await Promise.all(cards.map((card) => card.evaluate(shownText)));
      assert.equal(texts.length, queued.length, `one card per queued run: ${texts.join(' || ')}`);
      const repeated = queued.flatMap(({ title, target }) => {
        const card = texts.find((text) => timesIn(text, target) > 0);
        if (!card) return [`no card names ${target}`];
        return [
          [title, timesIn(card, title)],
          [target, timesIn(card, target)]
        ]
          .filter(([, times]) => times > 1)
          .map(([part, times]) => `"${part}" ${times} times in: ${card.replace(/\s+/g, ' ')}`);
      });
      assert.deepEqual(repeated, [], 'a queued card says one fact more than once');
    } finally {
      await context.close();
    }
  })
);
