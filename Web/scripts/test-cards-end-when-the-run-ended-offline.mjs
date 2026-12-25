import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { cachedCorruptionScan } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import {
  builtAppOrigin,
  nextRunRevision,
  operationRunRow,
  ordersOf,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

/**
 * A run can start and end while the page has lost its live connection, and the server does not
 * replay the events a page missed. Once the connection is back, the card that started the run must
 * be free again: the Corruption card shows the saved scan with its controls on, and a card whose
 * cache repair failed again offers Retry. Every order the lost connection, the click, the server's
 * steps and its answer can come in is run. Opens the built app (run `npm run build` first) in
 * Chromium, with every request and the live connection answered here. Runs only with
 * PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.
 */

const t = translator('en');
const RUN_ID = '33333333-4444-4555-8666-777777777777';
const RUN = `/api/operations/${RUN_ID}`;
const RETRY = `${RUN}/retry-repair`;
const DETECT = '/api/cache/corruption/detect';
const FREE_MS = 3000;

const LOST = 'the connection is lost';
const CLICK = 'the person clicks';
const STARTED = 'the server starts the run';
const ANSWER = 'the server answers the click';
const ENDED = 'the run ends';
const BACK = 'the connection is back';

/** The orders of `STEPS` in which each pair's first step comes before its second. */
const ordersWith = (pairs) =>
  ordersOf([LOST, CLICK, STARTED, ANSWER, ENDED, BACK]).filter((order) =>
    pairs.every(([first, second]) => order.indexOf(first) < order.indexOf(second))
  );
const MISSED_END = [
  [CLICK, STARTED],
  [STARTED, ANSWER],
  [STARTED, ENDED],
  [LOST, ENDED],
  [ENDED, BACK]
];

const folder = (path) => ({ readOnly: false, exists: true, writable: true, diskFull: false, path });

/**
 * Management > Logs & Cache with the Corruption card open, over a server that lists the run row
 * `listed.row` and answers the change `path` with `reply` when `ANSWER` comes. `steps` plays the
 * parts of the server and the connection.
 */
const openPage = async (browser, { path, reply, listed, answers, shown }) => {
  const stub = {
    ...makeStub(),
    '/api/system/permissions': { cache: folder('/cache'), logs: folder('/logs') },
    '/api/speeds/scan-blocked': { blocked: false }
  };
  const base = server(stub);
  const asked = Promise.withResolvers();
  const answered = Promise.withResolvers();
  const { context, page, hub } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: {
      'management-active-section': 'storage',
      'management-corruption-expanded': 'true'
    },
    route: async (route) => {
      const { pathname } = new URL(route.request().url());
      if (route.request().method() === 'POST' && pathname === path) {
        asked.resolve();
        await answered.promise;
        return route.fulfill({ json: reply });
      }
      if (pathname === '/api/operations/runs')
        return route.fulfill({
          json: { runs: listed.row ? [listed.row] : [], revision: nextRunRevision() }
        });
      if (pathname in answers) return route.fulfill({ json: answers[pathname]() });
      return base(route);
    },
    tab: 'management',
    shown
  });
  // The page ends a request at its own real-time limit, which can pass while `ANSWER` is held.
  await page.evaluate(() => {
    globalThis.AbortSignal.timeout = () => new globalThis.AbortController().signal;
  });
  await hub.handshakesReach(1);
  const gate = Promise.withResolvers();
  let connected = true;
  const show = (row) => {
    listed.row = row;
    if (connected && row) hub.send('OperationUpdated', row);
  };
  const steps = {
    [LOST]: async () => {
      const retried = Promise.withResolvers();
      await page.route(`${builtAppOrigin}/hubs/downloads/negotiate**`, async (route) => {
        retried.resolve();
        await gate.promise;
        return route.fallback();
      });
      connected = false;
      hub.drop();
      await retried.promise;
    },
    [ANSWER]: async () => {
      const landed = page.waitForResponse((response) => new URL(response.url()).pathname === path);
      answered.resolve();
      await landed;
    },
    [BACK]: async () => {
      gate.resolve();
      await hub.handshakesReach(2);
      connected = true;
    }
  };
  return { context, page, asked: asked.promise, show, steps };
};

/** Runs `order` on `page`, letting the page draw after each step. */
const play = async (page, steps, order) => {
  for (const step of order) {
    await steps[step]();
    await page.evaluate(settle);
  }
};

for (const status of ['running', 'queued'])
  test(
    `a corruption scan the server answered with "${status}" that ended offline leaves the card free`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      const orders = ordersWith(MISSED_END);
      assert.ok(orders.length > 0, 'no order was run');
      const stuck = [];
      const method = `button[aria-label="${t('management.corruption.methodAriaLabel')}"]`;
      await withBrowser(async (browser) => {
        for (const order of orders) {
          const scan = { ended: false };
          const { context, page, asked, show, steps } = await openPage(browser, {
            path: DETECT,
            reply: { operationId: RUN_ID, message: '', status },
            listed: { row: null },
            answers: {
              '/api/cache/corruption/cached': () =>
                scan.ended ? cachedCorruptionScan(5) : { hasCachedResults: false },
              [RUN]: () =>
                scan.ended
                  ? { id: RUN_ID, active: false, status: 'completed' }
                  : { id: RUN_ID, active: true, status }
            },
            shown: method
          });
          try {
            const picker = page.locator(method);
            const savedRow = page.locator(
              `button[aria-label="${t('management.corruption.expandDetails', { service: 'Steam' })}"]`
            );
            const card = page
              .locator('[role="button"]')
              .filter({ hasText: t('management.corruption.title') })
              .first();
            await play(
              page,
              {
                ...steps,
                [CLICK]: async () => {
                  await card
                    .getByRole('button', { name: t('management.actions.menuLabel') })
                    .click({ timeout: 5000 });
                  await page
                    .locator('.am-dropdown')
                    .getByRole('button', { name: t('common.scan'), exact: true })
                    .click({ timeout: 5000 });
                  await asked;
                  assert.equal(await picker.isEnabled(), false, 'the click started no scan');
                },
                [STARTED]: async () =>
                  show(
                    operationRunRow(RUN_ID, {
                      operationType: 'corruptionDetection',
                      name: 'Corruption Detection',
                      message: 'signalr.generic.unknown',
                      status
                    })
                  ),
                [ENDED]: async () => {
                  scan.ended = true;
                  show(null);
                }
              },
              order
            );
            const shows = await savedRow.waitFor({ timeout: FREE_MS }).then(
              () => true,
              () => false
            );
            // The run list is its own read, so it can land after the saved scan.
            const usable = await page
              .locator(`${method}:enabled`)
              .waitFor({ timeout: FREE_MS })
              .then(
                () => true,
                () => false
              );
            if (!shows || !usable)
              stuck.push(
                `${order.join(' -> ')} (saved scan shown: ${shows}, controls on: ${usable})`
              );
          } finally {
            await context.close();
          }
        }
      });
      assert.deepEqual(
        stuck,
        [],
        `the scan ended and the connection is back, but the card stays busy: ${stuck.join('; ')}`
      );
    }
  );

test(
  'a cache repair that failed again offline can be retried once the connection is back',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    // A repair fails out after three tries a minute apart, and the page drops the request after
    // five seconds, so the answer comes first.
    const orders = ordersWith([...MISSED_END, [ANSWER, ENDED]]);
    assert.ok(orders.length > 0, 'no order was run');
    const stuck = [];
    const row = (fields) =>
      operationRunRow(RUN_ID, {
        operationType: 'corruptionRemoval',
        name: 'Corruption Removal',
        message: 'signalr.generic.canceled',
        status: 'canceled',
        ...fields
      });
    const retryName = t('common.retry');
    const repairFailed = t('common.notifications.repairFailed', { reason: '' }).trim();
    const failedOut = () => row({ retained: true, repairing: false, repairError: 'disk busy' });
    await withBrowser(async (browser) => {
      for (const order of orders) {
        const { context, page, asked, show, steps } = await openPage(browser, {
          path: RETRY,
          reply: {},
          listed: { row: failedOut() },
          answers: { '/api/cache/corruption/cached': () => ({ hasCachedResults: false }) },
          shown: `text=${repairFailed}`
        });
        try {
          const card = page.locator('.sticky .container').filter({ hasText: repairFailed });
          const retry = card.getByRole('button', { name: retryName });
          const usable = () =>
            card
              .locator('button:not([aria-disabled="true"]):not([disabled])', { hasText: retryName })
              .waitFor({ timeout: FREE_MS })
              .then(
                () => true,
                () => false
              );
          assert.ok(await usable(), 'the failed repair offers no Retry');
          await play(
            page,
            {
              ...steps,
              [CLICK]: async () => {
                await retry.click({ timeout: 5000 });
                await asked;
              },
              [STARTED]: async () => show(row({ repairing: true, repairError: null })),
              [ENDED]: async () => show(failedOut())
            },
            order
          );
          if (!(await usable())) stuck.push(order.join(' -> '));
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(
      stuck,
      [],
      `the repair failed again and the connection is back, but Retry stays busy: ${stuck.join('; ')}`
    );
  }
);
