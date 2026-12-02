import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch } from './live-refetch-harness.mjs';
import { ALLOWED_LINES, refusedLines } from './scan-lines.mjs';
import {
  adminName,
  LIVING_ROOM,
  openClients,
  openTab,
  openUsers,
  pickRow,
  showList,
  withLivingRoom
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, at
// 1440 by 900 and 390 by 844, on the Dashboard, on Management > Storage, on Management > Clients
// and on the Users page. On Clients and Users it reads, for each pane in the list view and in the
// detail view, the computed borders of every visible element in the split card; on the Dashboard
// and Storage it reads the whole app. `refusedLines` decides what a line is (a tooltip arrow has no
// content box, and two stacked boxes can share one frame). Every line must sit on a primary part
// that `ALLOWED_LINES` names. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const translate = translator('en');

/**
 * The default answers with two prefill rules for any address and one for uitest-desk's address,
 * so rule rows stand next to each other, plus a second client.
 */
const twoRules = () => {
  const stub = withLivingRoom();
  stub['/api/stats/exclusions'] = {
    ...stub['/api/stats/exclusions'],
    rules: [
      { ip: '', mode: 'exclude', traffic: 'prefill', services: ['Steam'] },
      { ip: '', mode: 'hide', traffic: 'prefill', services: ['Epic'] },
      { ip: '192.168.1.30', mode: 'exclude', traffic: 'prefill', services: ['Steam'] }
    ]
  };
  return stub;
};

/** Scans the split card's list and, for each of `picks`, the detail pane that pick opens. */
const splitPanes = (picks) => async (page, scan, place) => {
  for (const pick of picks) {
    await showList(page, translate);
    await scan(page, '.split-view-card .split-view-list', `${place} list view`);
    await pickRow(page, translate, pick);
    await page.locator('.split-view-detail .pane-head').first().waitFor();
    await page.evaluate(settle);
    await scan(page, '.split-view-card .split-view-detail', `${place} "${pick}"`);
  }
};

/** Scans the whole app, its header, nav and footer included. */
const wholeApp = (page, scan, place) => scan(page, '#root', place);

const pages = [
  {
    name: 'Clients',
    open: openClients,
    stored: { 'management-active-section': 'clients' },
    look: splitPanes([
      translate('management.sections.clients.list.prefillTraffic'),
      translate('management.sections.clients.list.hostnameLookup'),
      'uitest-desk',
      LIVING_ROOM
    ])
  },
  {
    name: 'Users',
    open: openUsers,
    look: splitPanes([
      adminName,
      translate('activeSessions.access.title'),
      translate('user.panes.list.signIn')
    ])
  },
  {
    name: 'Dashboard',
    open: (browser, options) =>
      openTab(browser, { ...options, tab: 'dashboard', shown: '.stat-card-footer' }),
    look: wholeApp
  },
  {
    // With the "Cache slice size" accordion open, so an open accordion's body is scanned.
    name: 'Storage',
    open: (browser, options) =>
      openTab(browser, { ...options, tab: 'management', shown: '.collapsible-region.is-open' }),
    stored: {
      'management-active-section': 'storage',
      'management-cache-settings-expanded': 'true'
    },
    look: wholeApp
  }
];

test(
  'the Dashboard, Management > Storage, Clients and Users draw lines only on primary parts',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const refused = new Set();
      const scan = async (page, region, place) => {
        const lines = await page.evaluate(refusedLines, { allowed: ALLOWED_LINES, region });
        assert.ok(lines, `${place} shows ${region}`);
        const counts = new Map();
        for (const { path, side, near } of lines) {
          const key = `${place}: ${path} [${side}] in ${near}`;
          counts.set(key, (counts.get(key) ?? 0) + 1);
        }
        for (const [key, count] of counts) refused.add(`${key} (${count} drawn)`);
      };
      for (const width of [1440, 390]) {
        for (const { name, open, stored, look } of pages) {
          const { context, page } = await open(browser, {
            width,
            language: 'en',
            stored,
            route: server({
              ...twoRules(),
              '/api/dashboard/batch': dashboardBatch(),
              '/api/system/cache-slice-size': {}
            })
          });
          try {
            await look(page, scan, `${name} ${width}`);
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual([...refused], [], 'these lines sit below the primary level');
    })
);
