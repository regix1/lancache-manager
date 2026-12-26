import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { dialogButtonBoxes } from './dialog-button-boxes.mjs';
import { waitFor } from './tab-page.mjs';
import { builtAppOrigin, fakeHub, server, translator, withBrowser } from './transpile-module.mjs';

// A user starts a full scan from the Full Scan Required prompt. The scan ends without doing the
// work, so the server still asks for a full scan, and the Schedules row's "show the prompt" button
// must bring the prompt back. The scan's end reaches the page either as its DepotMappingComplete
// event, or not at all because the live connection dropped while the scan ended and the page
// reconnected afterwards (the server does not replay what a reconnecting page missed). In both
// orders the button must open the prompt. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded, against the built app (`npm run build` first).

const t = translator('en');
const promptTitle = t('app.fullScanRequired.title');
const startScan = t('modals.fullScan.full.startButton');
const startDownload = t('modals.fullScan.github.downloadButton');
const failedStart = t('management.schedules.runNowFailed', {
  service: t('management.schedules.services.depotMapping.displayName')
});
const EndEventArrives = 'the scan end event reaches the page';
const EndMissedDuringReconnect = 'the scan ends while the page reconnects';

const pendingFullScan = { changeGap: 1234, estimatedAppsToScan: 2468 };
const answers = {
  '/api/system/config': {
    cachePath: '/cache',
    logsPath: '/logs',
    dataPath: '/data',
    cacheDeleteMode: 'preserve',
    steamAuthMode: 'anonymous',
    timeZone: 'UTC',
    cacheWritable: true,
    logsWritable: true,
    dataSources: [
      {
        name: 'default',
        cachePath: '/cache',
        logsPath: '/logs',
        cacheWritable: true,
        logsWritable: true,
        enabled: true
      }
    ]
  },
  '/api/auth/status': {
    isAuthenticated: true,
    sessionType: 'admin',
    sessionId: 'session',
    authenticationSetupRequired: false,
    guestAccessEnabled: false,
    guestDurationHours: 6,
    authenticationEnabled: false
  },
  '/api/system/setup': {
    isCompleted: true,
    hasProcessedLogs: true,
    needsPostgresCredentials: false,
    accountExists: true,
    mainAdminRecoveryAvailable: false,
    currentSetupStep: null,
    dataSourceChoice: null,
    completedPlatforms: null,
    mode: 'embedded',
    postgresHost: null,
    postgresPort: null,
    postgresDatabase: null,
    postgresUser: null
  },
  // The scan ends without the work done, so the server keeps asking for it, and no depot run runs.
  '/api/system/schedules': [{ key: 'depotMapping', isRunning: false, pendingFullScan }],
  '/api/steam-api-keys/status': {
    isFullyOperational: true,
    canManage: true,
    version: 'V2Active',
    isV2Available: true,
    isV1Available: false,
    hasApiKey: false,
    message: 'Steam Web API V2 is available',
    lastChecked: '2026-11-12T12:00:00Z'
  }
};

/**
 * Runs in the page before the app: every request limit is held in `requestLimits` until the test
 * ends it, and `AbortSignal.any` is missing, as in some browsers the app is built for.
 */
const holdRequestLimits = () => {
  globalThis.requestLimits = [];
  globalThis.AbortSignal.any = undefined;
  globalThis.AbortSignal.timeout = () => {
    const controller = new AbortController();
    globalThis.requestLimits.push(controller);
    return controller.signal;
  };
};
const endRequestLimits = () => {
  for (const controller of globalThis.requestLimits.splice(0)) {
    controller.abort(new DOMException('The operation timed out.', 'TimeoutError'));
  }
};

for (const [name, api] of [
  [startDownload, 'import'],
  [startScan, 'rebuild']
]) {
  test(
    `the prompt stays on screen and says why when "${name}" fails before its run started`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    () =>
      withBrowser(async (browser) => {
        const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        await context.addInitScript(() =>
          globalThis.localStorage.setItem('lancache_language', 'en')
        );
        const page = await context.newPage();
        await page.route('**/*', server(answers));
        const requests = [];
        await page.route(`${builtAppOrigin}/api/depots/${api}**`, async (route) => {
          // The page also reads the state of a running scan below the same address.
          if (route.request().method() !== 'POST') return route.fallback();
          const refused = Promise.withResolvers();
          requests.push(refused);
          await refused.promise;
          await route.fulfill({ status: 500, json: {} });
        });
        const hub = await fakeHub(page);
        await page.goto(`${builtAppOrigin}/`);
        await hub.handshakesReach(1);
        const dialog = page.locator('[role="dialog"]');
        await waitFor(async () => {
          await page.evaluate(showPromptButton, pendingFullScan);
          return dialog.isVisible();
        }, 'the prompt never opened before the click');
        const boxes = await dialogButtonBoxes(page);
        // The dialog that is on screen now is marked, so one that closed and came back is told apart.
        await dialog.evaluate((element) => element.setAttribute('data-first', ''));
        const same = page.locator('[role="dialog"][data-first]');

        await dialog.getByRole('button', { name }).click();
        const busy = dialog.locator('button[aria-busy="true"]');
        await busy.waitFor();
        assert.deepEqual(await dialogButtonBoxes(page), boxes, 'a button moved while busy');
        requests[0].resolve();
        await busy.waitFor({ state: 'detached' });
        const reason = dialog.getByRole('alert');
        await reason.waitFor();
        assert.ok((await reason.innerText()).includes(failedStart), await reason.innerText());
        assert.equal(await page.getByText(failedStart, { exact: true }).count(), 1, 'a popup too');
        // The centered prompt grows by the box, so only the height on the screen may differ.
        const withReason = await dialogButtonBoxes(page);
        const sizes = (all) =>
          Object.entries(all).map(([label, [x, , width, height]]) => [label, x, width, height]);
        assert.deepEqual(sizes(withReason), sizes(boxes), 'a button changed its size');

        await dialog.getByRole('button', { name }).click();
        await busy.waitFor();
        assert.equal(await reason.isVisible(), true, 'the retry click took the reason away');
        assert.deepEqual(await dialogButtonBoxes(page), withReason, 'a button moved on retry');
        requests[1].resolve();
        await busy.waitFor({ state: 'detached' });
        assert.equal(await reason.isVisible(), true);
        assert.equal(await same.isVisible(), true, 'the prompt closed and came back');
        await context.close();
      })
  );
}

for (const between of ['nothing', 'a schedule change', 'a reconnect']) {
  test(
    `a failed download brings the prompt back when the schedules do not answer, with ${between} in between`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    () =>
      withBrowser(async (browser) => {
        const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        await context.addInitScript(() =>
          globalThis.localStorage.setItem('lancache_language', 'en')
        );
        await context.addInitScript(holdRequestLimits);
        const page = await context.newPage();
        await page.route('**/*', server(answers));
        // The request answers only once the import has ended; the test ends it by hand.
        const importEnd = Promise.withResolvers();
        let silent = false;
        let unanswered = 0;
        // The read of the last press on the button can come after the schedules went silent, so only
        // a read after the failed answer counts as the one the failure sends.
        let readsBeforeFailure = Infinity;
        await page.route(`${builtAppOrigin}/api/depots/import**`, async (route) => {
          await importEnd.promise;
          readsBeforeFailure = unanswered;
          await route.fulfill({ status: 500, json: {} });
        });
        await page.route(`${builtAppOrigin}/api/system/schedules`, (route) => {
          if (!silent) return route.fallback();
          unanswered += 1;
          return undefined;
        });
        const hub = await fakeHub(page);
        await page.goto(`${builtAppOrigin}/`);
        await hub.handshakesReach(1);
        const title = page.getByText(promptTitle, { exact: true });
        await waitFor(async () => {
          await page.evaluate(showPromptButton, pendingFullScan);
          return title.isVisible();
        }, 'the prompt never opened before the download');

        silent = true;
        const boxes = await dialogButtonBoxes(page);
        await page.getByRole('button', { name: startDownload }).click();
        await page.locator('[role="dialog"] button[aria-busy="true"]').waitFor();
        assert.deepEqual(await dialogButtonBoxes(page), boxes, 'a button moved while busy');
        hub.send('DepotMappingStarted', {
          operationId: '00000000-0000-0000-0000-000000000001',
          stageKey: 'signalr.depotMapping.github.downloading',
          scanMode: 'github',
          timestamp: '2026-11-12T12:00:00Z'
        });
        await title.waitFor({ state: 'hidden', timeout: 10_000 });
        importEnd.resolve();
        await waitFor(
          () => unanswered > readsBeforeFailure,
          'the schedules are not read after the failure'
        );
        const reads = unanswered;
        if (between === 'a schedule change') {
          hub.send('SchedulesUpdated', answers['/api/system/schedules']);
          await waitFor(() => unanswered > reads, 'the change is not read');
        } else if (between === 'a reconnect') {
          hub.drop();
          await hub.handshakesReach(2);
          await waitFor(() => unanswered > reads, 'the schedules are not read after the reconnect');
        }
        await page.evaluate(endRequestLimits);
        await title.waitFor({ state: 'visible', timeout: 10_000 });
        await context.close();
      })
  );
}

/** What the Schedules row's "show the prompt" button sends (SchedulesSection.tsx). */
const showPromptButton = (pending) =>
  globalThis.dispatchEvent(new CustomEvent('show-full-scan-modal', { detail: pending }));

for (const order of [EndEventArrives, EndMissedDuringReconnect]) {
  test(
    `after a full scan from the prompt that ends without the work done (${order}), the Schedules button brings the prompt back`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      assert.ok(
        existsSync(new URL('../dist/index.html', import.meta.url)),
        'run npm run build before this test'
      );
      const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
      const browser = await chromium.launch({ headless: true });
      try {
        const context = await browser.newContext({
          viewport: { width: 1280, height: 900 },
          timezoneId: 'UTC'
        });
        await context.addInitScript(() =>
          globalThis.localStorage.setItem('lancache_language', 'en')
        );
        const page = await context.newPage();
        await page.route('**/*', server(answers));
        let scanAsked;
        const scanStarted = new Promise((resolve) => {
          scanAsked = resolve;
        });
        await page.route(`${builtAppOrigin}/api/depots/rebuild**`, async (route) => {
          await route.fulfill({
            status: 202,
            json: { started: true, message: 'Depot rebuild started' }
          });
          scanAsked();
        });
        const hub = await fakeHub(page);
        await page.goto(`${builtAppOrigin}/`);
        await hub.handshakesReach(1);

        // The prompt is on screen, and the user starts the full scan from it. The button is pressed
        // again until the page has signed in and listens for it.
        const title = page.getByText(promptTitle, { exact: true });
        const visibleSoon = () =>
          title
            .waitFor({ timeout: 500 })
            .then(() => true)
            .catch(() => false);
        const pressUntilShown = async (presses) => {
          for (let press = 0; press < presses; press += 1) {
            await page.evaluate(showPromptButton, pendingFullScan);
            if (await visibleSoon()) return true;
          }
          return false;
        };
        assert.ok(
          await pressUntilShown(20),
          'the prompt never opened before the scan, so the page did not load'
        );
        await page.getByRole('button', { name: startScan }).click();
        await scanStarted;
        await title.waitFor({ state: 'hidden', timeout: 10_000 });

        if (order === EndEventArrives) {
          hub.send('DepotMappingComplete', {
            operationId: '00000000-0000-0000-0000-000000000001',
            success: false,
            status: 'failed',
            canceled: false,
            error: 'signalr.depotMapping.failed',
            stageKey: 'signalr.depotMapping.failed',
            scanMode: 'full',
            timestamp: '2026-11-12T12:00:00Z'
          });
        } else {
          // The scan ends while the socket is down; its end event goes to no one.
          hub.drop();
          await hub.handshakesReach(2);
        }

        // The user presses the button, and again while nothing shows, for five seconds.
        assert.ok(
          await pressUntilShown(10),
          `after the full scan ended (${order}) and the server still asks for a full scan, the ` +
            "Schedules row's button left the Full Scan Required prompt closed"
        );
        await context.close();
      } finally {
        await browser.close();
      }
    }
  );
}
