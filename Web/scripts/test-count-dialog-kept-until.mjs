import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { turn } from './component-hooks.mjs';
import {
  ApiError,
  cachedDetection,
  createDialogHarness,
  makeFinishedCountRow,
  makeStub
} from './count-dialog-harness.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import {
  assertFooterFits,
  COUNT_ID,
  countRoute,
  openRemoveDialog,
  started
} from './remove-dialog-page.mjs';
import { openTab, waitFor } from './tab-page.mjs';
import {
  bindLifted,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  moduleUrl,
  parseSource,
  server,
  settle,
  transpile,
  withBrowser
} from './transpile-module.mjs';

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
// The page clock freezes at the real time, so the count is kept until 18:30 of the day after next.
const KEPT_UNTIL = `${new Date(Date.now() + 2 * 86_400_000).toISOString().slice(0, 10)}T18:30:00Z`;

const compileRemoveServiceFromCache = () => {
  const api = parseSource('src/services/api.service.ts');
  const method = findSoleNode(
    api,
    'removeServiceFromCache method',
    (node) => ts.isMethodDeclaration(node) && node.name.getText(api) === 'removeServiceFromCache'
  ).getText(api);

  const source = transpile(
    `
    class ServiceApi {
      static getFetchOptions(options) { return options; }
      static async handleResponse(response) { return response.body; }
      ${method}
    }
  `,
    ts.ModuleKind.CommonJS
  );

  const urls = [];
  const ServiceApi = new Function(
    'fetch',
    'API_BASE',
    'CACHE_FILE_REMOVAL_SCOPE',
    'SAVE_TIMEOUT_MS',
    `${source}\nreturn ServiceApi;`
  )(
    async (url) => {
      urls.push(url);
      return { ok: true, status: 202, body: { operationId: 'rm-1', status: 'running' } };
    },
    '/api',
    'scope=all',
    30000
  );
  return { ServiceApi, urls };
};

test('confirmServiceRemoval sends maxFiles/maxBytes only for finished noLog counts (including 0,0) and keeps countChanged refusals open', async () => {
  const { ServiceApi, urls } = compileRemoveServiceFromCache();
  await ServiceApi.removeServiceFromCache('wsus', { maxFiles: 0, maxBytes: 0 });
  await ServiceApi.removeServiceFromCache('wsus', { maxFiles: 12, maxBytes: 4096 });
  await ServiceApi.removeServiceFromCache('wsus');

  assert.deepEqual(urls, [
    '/api/cache/services/wsus?scope=all&maxFiles=0&maxBytes=0',
    '/api/cache/services/wsus?scope=all&maxFiles=12&maxBytes=4096',
    '/api/cache/services/wsus?scope=all'
  ]);

  const confirmSource = liftConstArrow(DETECTOR, 'confirmServiceRemoval');
  const runCase = async ({
    countRemovalPath,
    cacheFileCount,
    cacheFileBytes,
    refuseWith = null
  }) => {
    const sent = [];
    let opened = { service_name: 'wsus' };
    let error = null;
    const handler = bindLifted(confirmSource, {
      serviceToRemove: opened,
      removalConfirming: false,
      countRemovalPath,
      cacheFileCount,
      cacheFileBytes,
      setRemovalConfirming: () => undefined,
      setServiceToRemove: (update) => {
        opened = typeof update === 'function' ? update(opened) : update;
      },
      setRemovalError: (update) => {
        error = typeof update === 'function' ? update(error) : update;
      },
      failedAttempt,
      getErrorMessage: (err) => err?.body?.stageKey ?? err?.message ?? String(err),
      getChangeErrorMessage: (err) => err?.body?.stageKey ?? err?.message ?? String(err),
      t: (key) => key,
      scheduleRemovalRefresh: () => undefined,
      onDataRefresh: () => undefined,
      runTrackedServiceRemoval: async ({ service, limits, notifyError }) => {
        sent.push({ service: service.service_name, limits });
        if (refuseWith) notifyError('failed', refuseWith);
      }
    });
    await handler();
    return { sent, opened, error };
  };

  // noLog with 0 files sends maxFiles=0, maxBytes=0
  const zeroNoLog = await runCase({
    countRemovalPath: 'noLog',
    cacheFileCount: 0,
    cacheFileBytes: 0
  });
  assert.deepEqual(zeroNoLog.sent, [{ service: 'wsus', limits: { maxFiles: 0, maxBytes: 0 } }]);
  assert.equal(zeroNoLog.opened, null);

  // logged count sends no limits
  const logged = await runCase({
    countRemovalPath: 'logged',
    cacheFileCount: 50,
    cacheFileBytes: 5000
  });
  assert.deepEqual(logged.sent, [{ service: 'wsus', limits: undefined }]);
  assert.equal(logged.opened, null);

  // failed or missing count (null figures) does not start removal and keeps the dialog open
  const failed = await runCase({
    countRemovalPath: null,
    cacheFileCount: null,
    cacheFileBytes: null
  });
  assert.deepEqual(failed.sent, []);
  assert.deepEqual(failed.opened, { service_name: 'wsus' });

  // countChanged refusal stays in open dialog with reason
  const refused = await runCase({
    countRemovalPath: 'noLog',
    cacheFileCount: 10,
    cacheFileBytes: 1000,
    refuseWith: new ApiError({
      status: 409,
      kind: 'conflict',
      body: { stageKey: 'signalr.serviceRemove.countChanged', error: 'Count changed' },
      message: 'Count changed'
    })
  });
  assert.deepEqual(refused.sent, [{ service: 'wsus', limits: { maxFiles: 10, maxBytes: 1000 } }]);
  assert.deepEqual(refused.opened, { service_name: 'wsus' });
  assert.equal(refused.error?.text, 'signalr.serviceRemove.countChanged');

  // runTrackedServiceRemoval forwards limits to ApiService.removeServiceFromCache
  const calls = [];
  const helperUrl = await compileToUrl(
    '../src/components/features/management/game-detection/cacheRemovalHelpers.ts',
    {
      react: moduleUrl('export const useCallback = (fn) => fn; export const useEffect = () => {};'),
      '@services/api.service': moduleUrl(
        'export const calls = []; export default { removeServiceFromCache: async (...args) => { calls.push(args); } };'
      ),
      '@contexts/notifications/constants': moduleUrl(
        'export const FAILED_TO_REMOVE_GAME_I18N_KEY = "failed"; export const FULL_PROGRESS_PERCENT = 100;'
      ),
      '@contexts/SignalRContext/useSignalR': moduleUrl(
        'export const useSignalR = () => ({ on: () => {}, off: () => {} });'
      ),
      '@contexts/notifications': moduleUrl('export const useNotifications = () => ({ runs: [] });'),
      '@/hooks/useTimeoutCallback': moduleUrl(
        'export const useTimeoutCallback = () => (fn) => fn();'
      ),
      './cacheDetectionData': moduleUrl(
        'export const pruneGamesByRemovalTarget = (x) => x; export const pruneServicesByRemovalTarget = (x) => x;'
      ),
      './cacheEntityFilters': moduleUrl('export const FULL_REMOVAL_REFRESH_DELAY_MS = 0;'),
      './gameRemovalEntity': moduleUrl(
        'export const classifyGameFromCacheInfo = () => ({ kind: "steamGame", steamAppId: 1 });'
      )
    }
  );
  const { runTrackedServiceRemoval } = await import(helperUrl);
  await runTrackedServiceRemoval({
    service: { service_name: 'wsus' },
    limits: { maxFiles: 0, maxBytes: 0 },
    notifyError: () => {
      calls.push('error');
    },
    t: (k) => k,
    scheduleRemovalRefresh: () => {
      calls.push('refresh');
    }
  });
  assert.deepEqual(calls, ['refresh']);

  // BulkRemovalContext forwards entry.limits (counted caps for no-log services, undefined for logged)
  const bulk = parseSource('src/contexts/BulkRemovalContext/BulkRemovalContext.tsx');
  const bulkCall = findSoleNode(
    bulk,
    'removeServiceFromCache call in BulkRemovalContext',
    (node) =>
      ts.isCallExpression(node) &&
      ts.isPropertyAccessExpression(node.expression) &&
      node.expression.name.getText(bulk) === 'removeServiceFromCache'
  );
  assert.equal(
    bulkCall.arguments.length,
    2,
    'BulkRemovalContext must pass serviceName and entry.limits'
  );
  assert.equal(
    bulkCall.arguments[1].getText(bulk),
    'entry.limits',
    'BulkRemovalContext must forward entry.limits as the second argument'
  );
});

test('count-dialog-harness stores expiresAt and removalPath from poll, flips past kept-until to expired while open and after reopen', async () => {
  let startCount = 0;
  let nowMs = Date.parse('2026-12-08T12:00:00Z');
  const expiresAt = '2026-12-08T13:00:00Z';
  const api = {
    startServiceCacheFileCount: () => {
      startCount += 1;
      return Promise.resolve({ operationId: `svc-${startCount}`, status: 'running' });
    },
    getCacheFileCountStatus: (operationId) => {
      if (operationId === 'svc-1') {
        return Promise.resolve({
          operationId,
          isProcessing: false,
          cacheFilesFound: 0,
          bytesFound: 0,
          expiresAt,
          removalPath: 'noLog'
        });
      }
      return Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.cacheFileCount.running'
      });
    },
    stopCacheFileCount: () => Promise.resolve()
  };

  const harness = createDialogHarness(api, { dialog: 'service', now: () => nowMs });
  const closeFirst = harness.open();
  let closeSecond = () => undefined;
  try {
    await turn();
    await turn();
    assert.equal(harness.state.removalPath.value, 'noLog');
    assert.equal(harness.modalProps().keptUntilTime, expiresAt);
    assert.equal(harness.modalProps().countExpired, false);

    // Once the stored expiry passes while the dialog stays open, kept-until hides, the count stays,
    // and the dialog says the shown count expired.
    nowMs = Date.parse('2026-12-08T13:00:01Z');
    assert.equal(harness.modalProps().keptUntilTime, undefined);
    assert.equal(harness.modalProps().countExpired, true);

    closeFirst();
    closeSecond = harness.open();
    await turn();
    assert.equal(harness.state.removalPath.value, null);
    assert.equal(harness.modalProps().keptUntilTime, undefined);
    assert.equal(harness.modalProps().countExpired, true);
  } finally {
    closeFirst();
    closeSecond();
  }

  // A completed count run card whose resultExpiresAt passed also marks a reopened count as expired.
  let cardNowMs = Date.parse('2026-12-08T12:30:00Z');
  const cardHarness = createDialogHarness(
    {
      startServiceCacheFileCount: () =>
        Promise.resolve({ operationId: 'svc-card', status: 'running' }),
      getCacheFileCountStatus: () =>
        Promise.resolve({
          operationId: 'svc-card',
          isProcessing: true,
          stageKey: 'signalr.cacheFileCount.running'
        }),
      stopCacheFileCount: () => Promise.resolve()
    },
    {
      dialog: 'service',
      now: () => cardNowMs,
      runs: [
        {
          type: 'cache_file_count',
          status: 'completed',
          targetKind: 'service',
          targetKey: 'riot',
          resultExpiresAt: expiresAt
        }
      ]
    }
  );
  const closeCard = cardHarness.open();
  try {
    await turn();
    assert.equal(cardHarness.modalProps().keptUntilTime, undefined);
    assert.equal(cardHarness.modalProps().countExpired, false);
    cardNowMs = Date.parse('2026-12-08T13:00:01Z');
    assert.equal(cardHarness.modalProps().countExpired, true);
  } finally {
    closeCard();
  }
});

test(
  'Remove dialog queued backgrounding, kept-until live clock switch, expired reopen, service limits, and viewport fit',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // 1. Queued dialog shows Count in background + hint, passes focus-visible check, closes without stop
      {
        const backgroundPosts = [];
        const stopPosts = [];
        const countRun = countRoute(started('queued'), { isProcessing: true, percentComplete: 0 });
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (
            req.method() === 'POST' &&
            url.pathname === `/api/cache/count/${COUNT_ID}/background`
          ) {
            backgroundPosts.push(url.pathname);
            return reqRoute.fulfill({ status: 204, body: '' });
          }
          if (req.method() === 'POST' && url.pathname === `/api/cache/count/${COUNT_ID}/stop`) {
            stopPosts.push(url.pathname);
            return reqRoute.fulfill({ status: 204, body: '' });
          }
          return countRun(reqRoute);
        };

        const { context, page } = await openRemoveDialog(browser, route);
        try {
          const dialog = page.locator('[role="dialog"]');

          const bgButton = dialog.getByRole('button', { name: 'Count in background', exact: true });
          assert.ok(await bgButton.isVisible(), 'Count in background must be visible while queued');
          const paragraphs = await dialog.locator('.alert p').allTextContents();
          assert.equal(
            paragraphs.length,
            3,
            `expected 3 separate lines, got ${JSON.stringify(paragraphs)}`
          );
          assert.ok(
            paragraphs.includes('Covers 1 depot.'),
            'depot scope must sit in its own paragraph'
          );
          assert.ok(
            paragraphs.some((line) => line.includes('one hour')),
            'background hint must say the result is kept for one hour'
          );

          await bgButton.focus();
          await page.keyboard.press('Tab');
          await page.keyboard.press('Shift+Tab');
          const ring = await bgButton.evaluate((el) => {
            const s = globalThis.getComputedStyle(el);
            return {
              outlineStyle: s.outlineStyle,
              outlineWidth: s.outlineWidth,
              boxShadow: s.boxShadow
            };
          });
          assert.ok(
            (ring.outlineStyle !== 'none' && ring.outlineWidth !== '0px') ||
              ring.boxShadow !== 'none',
            'Count in background must show a focus-visible ring'
          );

          await bgButton.click();
          await dialog.waitFor({ state: 'hidden', timeout: 5000 });
          await waitFor(
            () => backgroundPosts.length >= 1,
            'the background count request was not sent'
          );
          await page.waitForTimeout(150);
          assert.deepEqual(backgroundPosts, [`/api/cache/count/${COUNT_ID}/background`]);
          assert.deepEqual(stopPosts, [], 'backgrounding a queued count must not send stop');
        } finally {
          await context.close();
        }
      }

      // 2. Finished dialog shows server expiresAt via useFormattedDateTime, updates on 24h -> 12h switch,
      //    and says each fact once
      {
        const baseRoute = server(makeStub({ use24HourFormat: true }));
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (req.method() === 'POST' && url.pathname === '/api/cache/count/game/730') {
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: 'cnt-fin', status: 'running' }
            });
          }
          if (req.method() === 'GET' && url.pathname === '/api/cache/count/cnt-fin/status') {
            return reqRoute.fulfill({
              status: 200,
              json: {
                operationId: 'cnt-fin',
                isProcessing: false,
                percentComplete: 100,
                cacheFilesFound: 1234,
                bytesFound: 35 * 1024 * 1024 * 1024,
                expiresAt: KEPT_UNTIL,
                removalPath: 'logged'
              }
            });
          }
          if (req.method() === 'PUT' && url.pathname.startsWith('/api/user-preferences')) {
            return reqRoute.fulfill({ status: 200, json: {} });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openRemoveDialog(browser, route);
        try {
          const dialog = page.locator('[role="dialog"]');

          const text24 = await dialog.locator('.alert').innerText();
          assert.match(
            text24,
            /Count kept until .*18:30\./,
            `expected 24h kept-until in: ${text24}`
          );
          assert.equal(text24.match(/Count kept until/g)?.length, 1, 'kept-until said once');
          assert.equal(text24.match(/1,234/g)?.length, 1, 'file count said once');
          assert.equal(text24.match(/Covers 1 depot\./g)?.length, 1, 'depot line said once');
          assert.ok(!text24.includes('one hour'), 'background hint hidden after count finishes');

          // Switch time format from 24h to 12h without reopening the dialog.
          await page.evaluate(() => {
            globalThis.dispatchEvent(
              new globalThis.CustomEvent('preference-changed', {
                detail: { key: 'use24HourFormat', value: false }
              })
            );
          });
          await page.evaluate(settle);

          const text12 = await dialog.locator('.alert').innerText();
          assert.match(
            text12,
            /Count kept until .*6:30\s*PM\./,
            `expected 12h kept-until after live switch without reopening: ${text12}`
          );
        } finally {
          await context.close();
        }
      }

      // 3. Reopening after expiry shows countExpired, runs a new count, does not bleed to other games,
      //    and fits with footer inside viewport at every size assertFooterFits checks
      {
        let csStarts = 0;
        const baseRoute = server(makeStub());
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (req.method() === 'POST' && url.pathname === '/api/cache/count/game/730') {
            csStarts += 1;
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: `cnt-exp-${csStarts}`, status: 'running' }
            });
          }
          if (req.method() === 'POST' && url.pathname.startsWith('/api/cache/count/game/epic/')) {
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: 'cnt-epic-1', status: 'running' }
            });
          }
          if (req.method() === 'GET' && url.pathname === '/api/cache/count/cnt-exp-1/status') {
            return reqRoute.fulfill({
              status: 200,
              json: {
                operationId: 'cnt-exp-1',
                isProcessing: false,
                percentComplete: 100,
                cacheFilesFound: 1200,
                bytesFound: 35 * 1024 * 1024 * 1024,
                expiresAt: '2020-01-01T00:00:00Z',
                removalPath: 'logged'
              }
            });
          }
          if (
            req.method() === 'GET' &&
            (url.pathname === '/api/cache/count/cnt-exp-2/status' ||
              url.pathname === '/api/cache/count/cnt-epic-1/status')
          ) {
            return reqRoute.fulfill({
              status: 200,
              json: {
                operationId: url.pathname.split('/')[4],
                isProcessing: true,
                percentComplete: 20,
                stageKey: 'signalr.cacheFileCount.running'
              }
            });
          }
          if (req.method() === 'POST' && url.pathname.endsWith('/stop')) {
            return reqRoute.fulfill({ status: 204, body: '' });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            'management-active-section': 'storage',
            'management-game-cache-expanded': 'true'
          },
          route,
          tab: 'management',
          shown: '.mgmt-row',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const csRemove = page
            .locator('.mgmt-row', { hasText: 'Counter-Strike 2' })
            .first()
            .locator('button[aria-label="Remove"]');
          const dialog = page.locator('[role="dialog"]');

          await csRemove.click();
          await dialog.waitFor({ state: 'visible' });
          await dialog.locator('.alert').getByText('1,200').waitFor({ timeout: 5000 });
          await page.keyboard.press('Escape');
          await dialog.waitFor({ state: 'hidden', timeout: 5000 });

          await csRemove.click();
          await dialog.waitFor({ state: 'visible' });
          await waitFor(() => csStarts >= 2, 'reopen after expiry did not start a second count');
          await dialog
            .locator('.alert')
            .getByText('The earlier count expired. Wait for the new count to finish.')
            .waitFor({ timeout: 5000 });
          await page.waitForTimeout(200);
          assert.equal(csStarts, 2, 'reopen after expiry must start a new count');
          const expiredText = await dialog.locator('.alert').innerText();
          assert.ok(
            expiredText.includes('The earlier count expired. Wait for the new count to finish.'),
            `expected expired message in: ${expiredText}`
          );
          assert.ok(
            expiredText.includes('Counting the cache files this removal will delete'),
            'counting text must stay visible beside the expired line'
          );
          assert.ok(expiredText.includes('Covers 1 depot.'), 'depot line must stay visible');

          await assertFooterFits(
            page,
            'The earlier count expired. Wait for the new count to finish.'
          );

          // Opening another game must not show CS2's expired message.
          await page.setViewportSize({ width: 1440, height: 900 });
          await page.keyboard.press('Escape');
          await dialog.waitFor({ state: 'hidden', timeout: 5000 });
          await page
            .locator('.mgmt-row', { hasText: 'Fortnite' })
            .first()
            .locator('button[aria-label="Remove"]')
            .click();
          await dialog.waitFor({ state: 'visible' });
          await page.waitForTimeout(200);
          const epicText = await dialog.locator('.alert').innerText();
          assert.ok(!epicText.includes('earlier count expired'), 'expired message must not bleed');
        } finally {
          await context.close();
        }
      }

      // 4. Service confirm in browser: noLog 0-file sends maxFiles=0&maxBytes=0, logged sends no limits,
      //    and 409 countChanged stays in open dialog
      {
        const deleteRequests = [];
        let serviceAttempt = 0;
        const baseRoute = server(makeStub());
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (req.method() === 'POST' && url.pathname === '/api/cache/count/service/wsus') {
            serviceAttempt += 1;
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: `cnt-svc-${serviceAttempt}`, status: 'running' }
            });
          }
          if (req.method() === 'GET' && url.pathname.startsWith('/api/cache/count/cnt-svc-')) {
            if (serviceAttempt === 1) {
              return reqRoute.fulfill({
                status: 200,
                json: {
                  operationId: 'cnt-svc-1',
                  isProcessing: false,
                  percentComplete: 100,
                  cacheFilesFound: 0,
                  bytesFound: 0,
                  expiresAt: KEPT_UNTIL,
                  removalPath: 'noLog'
                }
              });
            }
            if (serviceAttempt === 2) {
              return reqRoute.fulfill({
                status: 200,
                json: {
                  operationId: 'cnt-svc-2',
                  isProcessing: false,
                  percentComplete: 100,
                  cacheFilesFound: 15,
                  bytesFound: 1500,
                  expiresAt: KEPT_UNTIL,
                  removalPath: 'logged'
                }
              });
            }
            return reqRoute.fulfill({
              status: 200,
              json: {
                operationId: 'cnt-svc-3',
                isProcessing: false,
                percentComplete: 100,
                cacheFilesFound: 10,
                bytesFound: 1000,
                expiresAt: KEPT_UNTIL,
                removalPath: 'noLog'
              }
            });
          }
          if (req.method() === 'DELETE' && url.pathname === '/api/cache/services/wsus') {
            deleteRequests.push(url.search);
            if (deleteRequests.length === 3) {
              return reqRoute.fulfill({
                status: 409,
                json: {
                  stageKey: 'signalr.serviceRemove.countChanged',
                  error: 'The cache count changed before removal.'
                }
              });
            }
            return reqRoute.fulfill({
              status: 202,
              json: {
                message: 'Started',
                serviceName: 'wsus',
                status: 'running',
                operationId: `rm-${deleteRequests.length}`
              }
            });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            'management-active-section': 'storage',
            'management-game-cache-expanded': 'true'
          },
          route,
          tab: 'management',
          shown: '.mgmt-row',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const wsusRemove = page
            .locator('.mgmt-row', { hasText: 'Wsus' })
            .first()
            .locator('button[aria-label="Remove"]');
          const dialog = page.locator('[role="dialog"]');
          const confirmBtn = dialog.getByRole('button', { name: 'Remove from Cache', exact: true });

          // Attempt 1: noLog with 0 files -> maxFiles=0&maxBytes=0
          await wsusRemove.click();
          await dialog.waitFor({ state: 'visible' });
          await page.waitForTimeout(200);
          await confirmBtn.click();
          await dialog.waitFor({ state: 'hidden', timeout: 5000 });
          assert.match(deleteRequests[0], /maxFiles=0&maxBytes=0/);

          // Attempt 2: logged -> no maxFiles/maxBytes
          await wsusRemove.click();
          await dialog.waitFor({ state: 'visible' });
          await page.waitForTimeout(200);
          await confirmBtn.click();
          await dialog.waitFor({ state: 'hidden', timeout: 5000 });
          assert.doesNotMatch(deleteRequests[1], /maxFiles|maxBytes/);

          // Attempt 3: noLog -> 409 countChanged stays in open dialog
          await wsusRemove.click();
          await dialog.waitFor({ state: 'visible' });
          await page.waitForTimeout(200);
          const refusedDelete = page.waitForResponse(
            (response) =>
              response.request().method() === 'DELETE' &&
              new URL(response.url()).pathname === '/api/cache/services/wsus'
          );
          await confirmBtn.click();
          await refusedDelete;
          await dialog.locator('[role="alert"]').waitFor({ timeout: 5000 });
          await page.waitForTimeout(200);
          assert.ok(await dialog.isVisible(), 'countChanged refusal must keep dialog open');
          const errAlert = await dialog.locator('[role="alert"]').innerText();
          assert.ok(errAlert.length > 0, 'refusal reason must be shown inside the dialog');
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  'finished count card Remove button opens the matching dialog for steam, epic, named, and service even with delayed games load, and opens no dialog when disabled',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const cases = [
        {
          label: 'Dashboard with held games load -> steam',
          tab: 'dashboard',
          shown: '.notification-card',
          stored: {
            'management-active-section': 'clients',
            'management-game-cache-expanded': 'false'
          },
          target: 'CS2 Display Label',
          targetKind: 'steam',
          targetKey: '730',
          holdGamesMs: 250,
          expectedDialogText: 'Counter-Strike 2',
          expectedCountPath: '/api/cache/count/game/730'
        },
        {
          label: 'Management > Clients -> epic',
          tab: 'management',
          shown: '.clients-split',
          stored: {
            'management-active-section': 'clients',
            'management-game-cache-expanded': 'false'
          },
          target: 'Fortnite Label',
          targetKind: 'epic',
          targetKey: 'fn-epic-id',
          holdGamesMs: 150,
          expectedDialogText: 'Fortnite',
          expectedCountPath: '/api/cache/count/game/epic/Fortnite'
        },
        {
          label: 'Management > Logs & Cache (already open) -> named',
          tab: 'management',
          shown: '.mgmt-row',
          stored: {
            'management-active-section': 'storage',
            'management-game-cache-expanded': 'true'
          },
          target: 'WoW Label',
          targetKind: 'named',
          targetKey: 'blizzard:wow',
          holdGamesMs: 0,
          expectedDialogText: 'World of Warcraft',
          expectedCountPath: '/api/cache/count/game/named/blizzard/World%20of%20Warcraft'
        },
        {
          label: 'Dashboard -> service',
          tab: 'dashboard',
          shown: '.notification-card',
          stored: {
            'management-active-section': 'settings',
            'management-game-cache-expanded': 'false'
          },
          target: 'Windows Update Label',
          targetKind: 'service',
          targetKey: 'wsus',
          holdGamesMs: 200,
          expectedDialogText: 'Wsus',
          expectedCountPath: '/api/cache/count/service/wsus'
        }
      ];

      for (const entry of cases) {
        const countStarts = [];
        const row = makeFinishedCountRow(`jump-${entry.targetKind}`, entry);
        const baseRoute = server(makeStub({ runs: [row] }));
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (
            entry.holdGamesMs > 0 &&
            req.method() === 'GET' &&
            url.pathname === '/api/games/detect/cached'
          ) {
            await new Promise((r) => setTimeout(r, entry.holdGamesMs));
            return reqRoute.fulfill({ status: 200, json: cachedDetection });
          }
          if (req.method() === 'POST' && url.pathname.startsWith('/api/cache/count/')) {
            countStarts.push(url.pathname);
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: `cnt-${entry.targetKind}`, status: 'running' }
            });
          }
          if (
            req.method() === 'GET' &&
            url.pathname.endsWith('/status') &&
            url.pathname.startsWith('/api/cache/count/')
          ) {
            return reqRoute.fulfill({
              status: 200,
              json: {
                operationId: `cnt-${entry.targetKind}`,
                isProcessing: false,
                percentComplete: 100,
                cacheFilesFound: 100,
                bytesFound: 1024 * 1024,
                expiresAt: KEPT_UNTIL,
                removalPath: 'logged'
              }
            });
          }
          if (req.method() === 'POST' && url.pathname.endsWith('/stop')) {
            return reqRoute.fulfill({ status: 204, body: '' });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: entry.stored,
          route,
          tab: entry.tab,
          shown: entry.shown,
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          await page
            .locator('.notification-card')
            .first()
            .getByRole('button', { name: 'Remove from Cache', exact: true })
            .click();

          const dialog = page.locator('[role="dialog"]');
          await dialog.waitFor({ state: 'visible', timeout: 5000 });
          await dialog.getByText(entry.expectedDialogText).first().waitFor({ timeout: 5000 });
          await waitFor(
            () => countStarts.includes(entry.expectedCountPath),
            `${entry.label}: expected count start ${entry.expectedCountPath}`
          );
          const dialogText = await dialog.innerText();
          assert.ok(
            dialogText.includes(entry.expectedDialogText),
            `${entry.label}: expected ${entry.expectedDialogText} in dialog, got: ${dialogText}`
          );
          assert.ok(
            countStarts.includes(entry.expectedCountPath),
            `${entry.label}: expected count start ${entry.expectedCountPath}, got ${JSON.stringify(countStarts)}`
          );
        } finally {
          await context.close();
        }
      }

      // Disabled row (canMapLogicalObjects: false): opens section, opens NO dialog, starts NO count
      {
        const countStarts = [];
        const row = makeFinishedCountRow('jump-disabled', {
          target: 'Counter-Strike 2',
          targetKind: 'steam',
          targetKey: '730'
        });
        const baseRoute = server(makeStub({ canMapLogicalObjects: false, runs: [row] }));
        const route = async (reqRoute) => {
          const req = reqRoute.request();
          const url = new URL(req.url());
          if (req.method() === 'POST' && url.pathname.startsWith('/api/cache/count/')) {
            countStarts.push(url.pathname);
            return reqRoute.fulfill({
              status: 200,
              json: { operationId: 'cnt-dis', status: 'running' }
            });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            'management-active-section': 'clients',
            'management-game-cache-expanded': 'false'
          },
          route,
          tab: 'dashboard',
          shown: '.notification-card',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          await page
            .locator('.notification-card')
            .first()
            .getByRole('button', { name: 'Remove from Cache', exact: true })
            .click();

          await page.locator('.mgmt-row').first().waitFor({ state: 'visible', timeout: 5000 });
          await page.waitForTimeout(250);
          assert.equal(
            await page.locator('[role="dialog"]').count(),
            0,
            'disabled row jump must open no dialog'
          );
          assert.deepEqual(countStarts, [], 'disabled row jump must not start a count');
        } finally {
          await context.close();
        }
      }
    });
  }
);
