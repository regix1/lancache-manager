import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch } from './live-refetch-harness.mjs';
import { countRoute, finishedCount, openRemoveDialog, started } from './remove-dialog-page.mjs';
import { answers, openTab, shownText } from './tab-page.mjs';
import { operationRunRow, server, settle, withBrowser } from './transpile-module.mjs';

// In the built app (run `npm run build` first), the whole text of the cache-file count card and of
// the Remove dialog's count is read in every state each one reaches, and no fact is said twice:
// no sentence repeats, no status word shows twice, and each named fact shows exactly once.

const STATUS_WORDS = [
  'queued',
  'running',
  'completed',
  'failed',
  'canceled',
  'canceling',
  'stalled'
];
const KEPT_UNTIL = new Date(Date.now() + 86_400_000).toISOString();

const timesIn = (text, fact) => text.toLowerCase().split(fact.toLowerCase()).length - 1;

const assertSaysEachFactOnce = (text, facts, where) => {
  const sentences = text
    .split('\n')
    .flatMap((line) => line.split(/(?<=[.!?])\s+/))
    .map((sentence) => sentence.trim().toLowerCase())
    .filter(Boolean);
  assert.equal(
    new Set(sentences).size,
    sentences.length,
    `${where}: a sentence repeats in:\n${text}`
  );
  for (const word of STATUS_WORDS) {
    const said = text.toLowerCase().match(new RegExp(`\\b${word}\\b`, 'g'))?.length ?? 0;
    assert.ok(said <= 1, `${where}: "${word}" said ${said} times in:\n${text}`);
  }
  for (const fact of facts) {
    assert.equal(timesIn(text, fact), 1, `${where}: "${fact}" not said exactly once in:\n${text}`);
  }
};

const countRun = (overrides) =>
  operationRunRow('op-count', {
    operationType: 'cacheFileCount',
    name: 'Cache File Count (Counter-Strike 2)',
    target: 'Counter-Strike 2',
    percentComplete: 0,
    message: 'signalr.cacheFileCount.running',
    ...overrides
  });

// The count run is the only card until the failed and canceled runs arrive.
const countCardText = async (page) => {
  await page.evaluate(settle);
  return page.locator('.notification-card').first().evaluate(shownText);
};

test(
  'the count card says each fact once while queued, running, finished, failed and canceling',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({
          ...answers(),
          '/api/system/schedules/notification-display-mode': { mode: 'full' },
          '/api/system/schedules': [],
          '/api/system/refresh-rate': { refreshRate: 'LIVE' },
          '/api/dashboard/batch': dashboardBatch(),
          '/api/operations/runs': { runs: [countRun({ status: 'queued' })], revision: 999 }
        }),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        assertSaysEachFactOnce(await countCardText(page), ['queued'], 'queued card');

        hub.send('OperationUpdated', countRun({ status: 'running', percentComplete: 10 }));
        await page.waitForSelector('.notification-progress-track');
        assertSaysEachFactOnce(
          await countCardText(page),
          ['Counting the cache files this removal will delete'],
          'running card'
        );

        hub.send(
          'OperationUpdated',
          countRun({
            status: 'completed',
            percentComplete: 100,
            message: 'signalr.cacheFileCount.ready',
            retained: true,
            targetKind: 'steam',
            targetKey: '730',
            resultExpiresAt: KEPT_UNTIL
          })
        );
        await page.waitForSelector('.notification-card__remove');
        assertSaysEachFactOnce(
          await countCardText(page),
          ['Count finished', 'Count kept until', 'Remove from Cache'],
          'finished card'
        );

        hub.send(
          'OperationUpdated',
          operationRunRow('op-count-failed', {
            operationType: 'cacheFileCount',
            name: 'Cache File Count (Portal)',
            target: 'Portal',
            status: 'failed',
            percentComplete: 40,
            message: 'signalr.cacheFileCount.running',
            error: 'errors.cache.countFailed',
            // The server keeps a failed ending until someone closes it.
            retained: true,
            // A run first seen in a push must be newer than the listed revision (999).
            revision: 1001
          })
        );
        const failedCard = page.locator('.notification-card', { hasText: 'Portal' }).first();
        await failedCard.waitFor({ state: 'visible' });
        await page.evaluate(settle);
        assertSaysEachFactOnce(await failedCard.evaluate(shownText), [], 'failed card');

        // A canceled count leaves at once (`runStore.ts`, the ending rules), so the last state a
        // canceled count card shows is Canceling.
        const canceling = (status, revision) =>
          operationRunRow('op-count-canceling', {
            operationType: 'cacheFileCount',
            name: 'Cache File Count (Dota 2)',
            target: 'Dota 2',
            status,
            percentComplete: 40,
            message: 'signalr.cacheFileCount.running',
            revision
          });
        hub.send('OperationUpdated', canceling('running', 1002));
        hub.send('OperationUpdated', canceling('canceling', 1003));
        const cancelingCard = page.locator('.notification-card', { hasText: 'Dota 2' }).first();
        await cancelingCard.waitFor({ state: 'visible' });
        await page.evaluate(settle);
        assertSaysEachFactOnce(await cancelingCard.evaluate(shownText), [], 'canceling card');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'the whole Remove dialog says each fact once while its count is queued, running, finished and failed',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const name = 'Counter-Strike 2';
      const depot = 'Covers 1 depot.';
      const states = [
        {
          where: 'queued dialog',
          route: countRoute(started('queued'), { isProcessing: true, percentComplete: 0 }),
          facts: [name, depot, 'one hour', 'Count in background']
        },
        {
          where: 'running dialog',
          route: countRoute(started('running'), {
            isProcessing: true,
            percentComplete: 20,
            stageKey: 'signalr.cacheFileCount.running'
          }),
          facts: [name, depot, 'Counting the cache files this removal will delete']
        },
        {
          where: 'finished dialog',
          route: countRoute(started('running'), finishedCount(KEPT_UNTIL)),
          facts: [name, depot, '1,234', 'Count kept until']
        },
        {
          where: 'failed dialog',
          route: countRoute((route) => route.fulfill({ status: 500, json: {} }), {}),
          facts: [name, depot, 'could not be counted']
        }
      ];
      for (const state of states) {
        const { context, page } = await openRemoveDialog(browser, state.route);
        try {
          const text = await page.locator('[role="dialog"]').innerText();
          assertSaysEachFactOnce(text, state.facts, state.where);
        } finally {
          await context.close();
        }
      }
    });
  }
);
