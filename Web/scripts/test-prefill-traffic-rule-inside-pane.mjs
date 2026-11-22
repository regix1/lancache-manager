import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { openTab } from './tab-page.mjs';
import { server, settle } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, goes
// to Management > Clients, opens the Prefill traffic pane holding one prefill rule for any
// address, and measures what the user sees. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const dist = new URL('../dist/', import.meta.url);
const english = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url), 'utf8')
);
const clients = english.management.sections.clients;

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
  '/api/stats/exclusions': {
    ips: [],
    rules: [{ ip: '', mode: 'exclude', traffic: 'prefill', services: [] }],
    unmeasuredPrefillPlatforms: [],
    prefillRunAddresses: []
  },
  // The Clients card waits for the nickname list and the known addresses as well as the rules.
  '/api/client-groups': [],
  '/api/stats/clients': []
};

// Runs in the page. The container is the visible pane box; the row is the rule row inside it, and
// its controls are every visible button, field and segmented control in the row.
const measurePane = () => {
  const document = globalThis.document;
  const visible = (element) => element.getClientRects().length > 0;
  const pane = [...document.querySelectorAll('.split-view-detail')].find(visible);
  const row = pane?.querySelector('.clients-exclusion-row');
  if (!pane || !row) return { found: false };
  const box = (element) => {
    const rect = element.getBoundingClientRect();
    return { left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom };
  };
  return {
    found: true,
    width: globalThis.innerWidth,
    pane: box(pane),
    segmented: [...row.querySelectorAll('[role="radiogroup"]')].filter(visible).length,
    controls: [...row.querySelectorAll('button, input, select, [role="radiogroup"]')]
      .filter(visible)
      .map((element) => ({
        name:
          element.getAttribute('aria-label') ||
          element.textContent.trim() ||
          element.getAttribute('role') ||
          element.tagName,
        ...box(element)
      }))
  };
};

const openPane = async (browser, deviceScaleFactor) => {
  const { context, page } = await openTab(browser, {
    width: 1280,
    deviceScaleFactor,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route: server(answers),
    tab: 'management',
    shown: '.clients-split'
  });
  await page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
  await page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();
  return { context, page };
};

test(
  'the prefill traffic pane keeps its any-address rule controls inside the pane',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      for (const deviceScaleFactor of [1, 1.1]) {
        const { context, page } = await openPane(browser, deviceScaleFactor);
        try {
          for (const viewport of [
            { width: 1280, height: 800 },
            { width: 390, height: 844 }
          ]) {
            await page.setViewportSize(viewport);
            await page.waitForFunction((width) => globalThis.innerWidth === width, viewport.width);
            // A phone shows the list first; picking the pinned row again opens the pane.
            const row = page.locator('.split-view-detail .clients-exclusion-row').first();
            if (!(await row.isVisible())) {
              await page
                .getByText(clients.list.prefillTraffic, { exact: true })
                .locator('visible=true')
                .first()
                .click();
              await row.waitFor();
            }
            await page.evaluate(settle);
            const measured = await page.evaluate(measurePane);
            const where = `${viewport.width}x${viewport.height} at scale ${deviceScaleFactor}`;
            assert.ok(measured.found, `the Prefill traffic pane and its rule show at ${where}`);
            assert.equal(measured.width, viewport.width, `viewport width at ${where}`);
            assert.ok(
              measured.controls.length > 0,
              `the prefill rule row has controls at ${where}`
            );
            // An any-address rule can only be a prefill rule, so the row holds its mode control
            // and no traffic control.
            assert.equal(
              measured.segmented,
              1,
              `the prefill rule row draws one segmented control at ${where}`
            );
            for (const control of measured.controls) {
              assert.ok(
                control.left >= measured.pane.left - 0.5 &&
                  control.right <= measured.pane.right + 0.5 &&
                  control.top >= measured.pane.top - 0.5 &&
                  control.bottom <= measured.pane.bottom + 0.5,
                `at ${where} the prefill rule control "${control.name}" spans ` +
                  `x=${control.left}..${control.right}, y=${control.top}..${control.bottom} ` +
                  `but the pane spans x=${measured.pane.left}..${measured.pane.right}, ` +
                  `y=${measured.pane.top}..${measured.pane.bottom}`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
    } finally {
      await browser.close();
    }
  }
);

// Runs in the page. The pane's warnings whose text is `text`, with the box of each and of the
// pane's Add prefill rule button, the field column the warnings share.
const measureWarnings = ([text, addLabel]) => {
  const document = globalThis.document;
  const visible = (element) => element.getClientRects().length > 0;
  const pane = [...document.querySelectorAll('.split-view-detail')].find(visible);
  if (!pane) return { found: false };
  const box = (element) => {
    const rect = element.getBoundingClientRect();
    return { left: rect.left, right: rect.right };
  };
  const add = [...pane.querySelectorAll('button')].find(
    (button) => visible(button) && button.textContent.trim() === addLabel
  );
  return {
    found: true,
    field: add ? box(add) : null,
    warnings: [...pane.querySelectorAll('.alert-warning')]
      .filter((alert) => visible(alert) && alert.textContent.trim() === text)
      .map(box)
  };
};

const HISTORY_EVENTS = [
  'EpicPrefillHistoryUpdated',
  'BattleNetPrefillHistoryUpdated',
  'RiotPrefillHistoryUpdated',
  'XboxPrefillHistoryUpdated',
  'PrefillHistoryUpdated'
];

test(
  'the prefill traffic pane names a service whose last prefill run recorded no address, and a downloads refresh or a prefill history event reloads it',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const steamName = english.prefill.persistent.services.steam;
    const warningText = clients.prefill.lastRunUnmeasured.replace('{{service}}', steamName);
    const prefillRule = { ip: '', mode: 'exclude', traffic: 'prefill', services: [] };
    const exclusions = (rules, unmeasuredPrefillPlatforms) => ({
      ips: [],
      rules,
      unmeasuredPrefillPlatforms,
      prefillRunAddresses: []
    });
    const live = { ...answers, '/api/stats/exclusions': exclusions([prefillRule], []) };
    let reads = 0;
    const answer = server(live);
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      const { context, page, hub } = await openTab(browser, {
        width: 1280,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: (route) => {
          if (new URL(route.request().url()).pathname === '/api/stats/exclusions') reads += 1;
          return answer(route);
        },
        tab: 'management',
        shown: '.clients-split'
      });
      await hub.handshakesReach(1);
      await page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
      await page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();

      const warnings = async () => {
        await page.evaluate(settle);
        return page.evaluate(measureWarnings, [warningText, clients.addPrefillRule]);
      };
      // Waits past the reload debounce, then for the read the event started to be drawn.
      const deliver = async (target, argument) => {
        const before = reads;
        hub.send(target, argument);
        for (let waited = 0; reads === before && waited < 5000; waited += 100) {
          await page.waitForTimeout(100);
        }
        await page.waitForTimeout(1500);
        return reads - before;
      };

      const empty = await warnings();
      assert.ok(empty.found, 'the Prefill traffic pane is open');
      assert.deepEqual(empty.warnings, [], 'an empty list names no service');

      // The ingest has read past the run's end; the next downloads refresh brings the warning.
      live['/api/stats/exclusions'] = exclusions([prefillRule], ['Steam']);
      assert.equal(
        await deliver('DownloadsRefresh', { reason: 'logs-processed' }),
        1,
        'a downloads refresh reloads the exclusions once'
      );
      const shown = await warnings();
      assert.equal(shown.warnings.length, 1, `one warning reads "${warningText}"`);
      assert.ok(shown.field, 'the Add prefill rule button marks the field column');
      for (const edge of ['left', 'right']) {
        assert.ok(
          Math.abs(shown.warnings[0][edge] - shown.field[edge]) <= 1,
          `the warning's ${edge} edge ${shown.warnings[0][edge]} sits on the field column's ` +
            `${shown.field[edge]}`
        );
      }

      for (const target of HISTORY_EVENTS) {
        // A newer run of the service that recorded its address ends; its history event clears it.
        if (target === HISTORY_EVENTS.at(-1)) {
          live['/api/stats/exclusions'] = exclusions([prefillRule], []);
        }
        assert.equal(
          await deliver(target, { sessionId: 'steam-session' }),
          1,
          `${target} reloads the exclusions once`
        );
      }
      assert.deepEqual(
        (await warnings()).warnings,
        [],
        'the history event of a measured run clears the warning without a reload'
      );

      // With no prefill rule saved the list names nothing, whatever the server lists.
      live['/api/stats/exclusions'] = exclusions([], ['Steam']);
      await deliver('DownloadsRefresh', { reason: 'logs-processed' });
      assert.deepEqual(
        (await warnings()).warnings,
        [],
        'no warning shows while no prefill rule is saved'
      );
      await context.close();
    } finally {
      await browser.close();
    }
  }
);

test(
  'the prefill traffic help dates the runs recorded before addresses from what this server sends, and leaves them out when it sends none',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    assert.ok(existsSync(new URL('index.html', dist)), 'run npm run build before this test');
    const [before, after] = clients.prefill.cannotRecognize.split('{{date}}');
    assert.ok(after !== undefined, 'the sentence has a date to fill');
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    // Two servers whose last run without addresses started on different days, and one with none.
    const servers = [
      { lastRunBeforeAddressesUtc: '2025-03-14T09:30:00Z', year: '2025' },
      { lastRunBeforeAddressesUtc: '2026-11-15T18:05:00Z', year: '2026' },
      { lastRunBeforeAddressesUtc: undefined }
    ];
    const dates = [];
    try {
      for (const { lastRunBeforeAddressesUtc, year } of servers) {
        const { context, page } = await openTab(browser, {
          width: 1280,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...answers,
            '/api/stats/exclusions': {
              ...answers['/api/stats/exclusions'],
              lastRunBeforeAddressesUtc
            }
          }),
          tab: 'management',
          shown: '.clients-split'
        });
        try {
          await page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
          await page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();
          await page
            .locator('.split-view-detail')
            .getByRole('button', { name: clients.prefill.helpLabel, exact: true })
            .click();
          await page.locator('.help-popover-sections p').first().waitFor();
          await page.evaluate(settle);
          const [sentence] = (await page.locator('.help-popover-sections p').allTextContents()).map(
            (text) => text.trim()
          );
          if (lastRunBeforeAddressesUtc === undefined) {
            assert.equal(
              sentence,
              clients.prefill.cannotRecognizeNoEarlierRuns,
              'a server with no run from before addresses lists no earlier runs'
            );
            continue;
          }
          assert.ok(
            sentence.startsWith(before) && sentence.endsWith(after),
            `the help reads the sentence with a date filled in: "${sentence}"`
          );
          const date = sentence.slice(before.length, sentence.length - after.length);
          assert.ok(
            date.includes(year),
            `a server whose last run without addresses started ${lastRunBeforeAddressesUtc} reads "${date}"`
          );
          assert.equal(date.includes('2026-11-03'), false, `no fixed day is shown: "${date}"`);
          dates.push(date);
        } finally {
          await context.close();
        }
      }
      assert.notEqual(dates[0], dates[1], 'two servers read different dates');
    } finally {
      await browser.close();
    }
  }
);
