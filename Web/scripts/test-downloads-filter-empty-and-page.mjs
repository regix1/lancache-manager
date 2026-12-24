import assert from 'node:assert/strict';
import test from 'node:test';
import {
  adminAnswers,
  dashboardBatch,
  downloadsRoute,
  emptyRows
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { answers, GUEST, openTab, waitFor } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Browser checks for Downloads and Dashboard filter/empty-state/pagination behaviors (run
// `npm run build` first): saved client group filter failures and hidden guest nicknames, empty
// filtered time ranges, and pages past the end while clamping back.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const GROUP_IP = '192.168.1.30';
const GROUP_FIVE = {
  id: 5,
  nickname: 'Lab Group',
  description: null,
  separateMemberRows: false,
  memberIps: [GROUP_IP],
  createdAtUtc: '2026-12-01T10:00:00Z',
  updatedAtUtc: '2026-12-01T10:00:00Z'
};

const makeDownloadItem = (index, overrides = {}) => ({
  id: `grp-page-${index}`,
  startTimeUtc: '2026-12-07T11:30:00Z',
  endTimeUtc: '2026-12-07T12:00:00Z',
  lastStartTimeUtc: '2026-12-07T11:30:00Z',
  depotId: 1000 + index,
  depotIds: [1000 + index],
  appName: `Paged Game ${index}`,
  hasRealGameName: true,
  steamAppId: 200000 + index,
  epicAppId: null,
  battleNetAppId: null,
  riotAppId: null,
  xboxAppId: null,
  service: 'steam',
  datasource: 'default',
  clientIp: GROUP_IP,
  clientIps: [GROUP_IP],
  averageBytesPerSecond: 20_000_000,
  cacheHitBytes: 700,
  cacheMissBytes: 300,
  cacheHitPercent: 70,
  totalBytes: 1000,
  requestCount: 1,
  downloadIds: [index],
  isEvicted: false,
  isPartiallyEvicted: false,
  ...overrides
});

const makeBatchGroup = (overrides = {}) => ({
  id: 'batch-grp-1',
  name: 'Portal 2',
  type: 'game',
  service: 'steam',
  totalBytes: 4096,
  cacheHitBytes: 3072,
  cacheMissBytes: 1024,
  count: 1,
  firstSeen: '2026-12-07T11:00:00Z',
  lastSeen: '2026-12-07T12:00:00Z',
  isEvicted: false,
  isPartiallyEvicted: false,
  hasRealGameName: true,
  clientIps: [GROUP_IP],
  downloadIds: [11],
  ...overrides
});

const makePrefillSession = (index) => ({
  id: index,
  sessionId: `prefill-session-${index}`,
  containerName: `prefill-${index}`,
  accountUsername: `user-${index}`,
  status: 'Cleaned',
  isAuthenticated: false,
  createdAtUtc: '2026-12-07T10:00:00Z',
  endedAtUtc: '2026-12-07T11:00:00Z',
  expiresAtUtc: '2026-12-08T10:00:00Z',
  isLive: false,
  platform: 'Steam',
  username: `user-${index}`,
  isPersistent: false
});

const pageAnswer = (url, items, totalItems, currentPage = 1, pageSize = 20) => ({
  items,
  totalItems,
  totalDownloads: totalItems,
  totalPages: totalItems === 0 ? 0 : Math.ceil(totalItems / pageSize),
  currentPage,
  pageSize: Number(new URL(url).searchParams.get('pageSize')) || pageSize
});

test(
  'saved client group filter shows an error on group read failure and uses all clients while guest nicknames are hidden',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const noMatches = t('ui.dropdown.noMatches');
      const retryLabel = t('common.retry');

      // Downloads page (normal and retro): failed group read with a saved group filter.
      for (const view of ['normal', 'retro']) {
        let groupCalls = 0;
        let groupsFail = true;
        const clientParams = [];
        const baseRoute = downloadsRoute({
          '/api/dashboard/batch': dashboardBatch(),
          '/api/client-groups': []
        });
        const route = async (reqRoute) => {
          const request = reqRoute.request();
          const url = new URL(request.url());
          if (url.pathname === '/api/client-groups' && request.method() === 'GET') {
            groupCalls += 1;
            if (groupsFail) {
              await reqRoute.fulfill({ status: 500, json: { error: 'group read failed' } });
              return;
            }
            await reqRoute.fulfill({ json: [GROUP_FIVE] });
            return;
          }
          if (url.pathname === '/api/downloads/retro') {
            const clientParam = url.searchParams.get('client');
            clientParams.push(clientParam);
            if (clientParam === 'group-5') {
              await reqRoute.fulfill({ json: emptyRows(request.url()) });
              return;
            }
            await reqRoute.fulfill({
              json: pageAnswer(request.url(), [makeDownloadItem(1)], 1, 1, 20)
            });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_time_range: 'live',
            lancache_downloads_view_mode: view,
            lancache_downloads_client: 'group-5'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await waitFor(() => groupCalls >= 1, `${view}: expected /api/client-groups read`);
          await page.waitForTimeout(300);
          await page.evaluate(settle);

          if (clientParams.includes('group-5')) {
            issues.push(`${view}: sent raw client=group-5 after /api/client-groups failed`);
          }
          if ((await page.getByText(noMatches, { exact: true }).count()) > 0) {
            issues.push(`${view}: showed "${noMatches}" after /api/client-groups failed`);
          }
          const retryButton = page
            .locator('main [role="alert"]')
            .getByRole('button', { name: retryLabel, exact: true })
            .first();
          if ((await retryButton.count()) === 0) {
            issues.push(
              `${view}: showed no error alert with Retry after /api/client-groups failed`
            );
          } else {
            groupsFail = false;
            const beforeRetry = groupCalls;
            await retryButton.click();
            await waitFor(
              () => groupCalls > beforeRetry && clientParams.includes(GROUP_IP),
              `${view}: Retry did not reload client groups and resolve group-5`
            );
            await page
              .getByText('Paged Game 1', { exact: true })
              .first()
              .waitFor({ state: 'visible' });
          }
        } finally {
          await context.close();
        }
      }

      // Downloads page guest: nicknames hidden treats saved group-5 as all clients and restores it when shown again.
      {
        let nicknames = false;
        const clientParams = [];
        const stub = answers();
        stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...GUEST };
        stub['/api/dashboard/batch'] = dashboardBatch();
        const baseRoute = server(stub);
        const route = async (reqRoute) => {
          const request = reqRoute.request();
          const url = new URL(request.url());
          if (url.pathname === '/api/system/default-guest-preferences') {
            await reqRoute.fulfill({
              json: { ...stub[url.pathname], showClientNicknames: nicknames }
            });
            return;
          }
          if (url.pathname === '/api/client-groups' && request.method() === 'GET') {
            if (!nicknames) {
              await reqRoute.fulfill({ status: 403, json: {} });
              return;
            }
            await reqRoute.fulfill({ json: [GROUP_FIVE] });
            return;
          }
          if (url.pathname === '/api/downloads/retro') {
            const clientParam = url.searchParams.get('client');
            clientParams.push(clientParam);
            if (clientParam === 'group-5') {
              await reqRoute.fulfill({ json: emptyRows(request.url()) });
              return;
            }
            await reqRoute.fulfill({
              json: pageAnswer(request.url(), [makeDownloadItem(2)], 1, 1, 20)
            });
            return;
          }
          if (url.pathname === '/api/downloads/associations/batch' && request.method() === 'POST') {
            await reqRoute.fulfill({ json: {} });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_time_range: 'live',
            lancache_downloads_view_mode: 'normal',
            lancache_downloads_client: 'group-5'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await hub.handshakesReach(1);
          await waitFor(
            () => clientParams.length >= 1,
            'guest downloads: expected initial /api/downloads/retro read'
          );
          await page.evaluate(settle);
          if (clientParams.includes('group-5')) {
            issues.push('guest downloads (nicknames hidden): sent raw client=group-5');
          }
          if ((await page.getByText(noMatches, { exact: true }).count()) > 0) {
            issues.push(`guest downloads (nicknames hidden): showed "${noMatches}"`);
          }
          nicknames = true;
          hub.send('DefaultGuestPreferencesChanged', { key: 'showClientNicknames', value: true });
          await waitFor(
            () => clientParams.includes(GROUP_IP),
            'guest downloads: saved group-5 did not come back when nicknames were turned back on'
          ).catch((error) => issues.push(error.message));
        } finally {
          await context.close();
        }
      }

      // Dashboard RecentDownloadsPanel guest: pick a group while nicknames are on, then turn them off.
      {
        let nicknames = true;
        const batchClientsAfterHide = [];
        let hiddenSent = false;
        const stub = answers();
        stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...GUEST };
        stub['/api/client-groups'] = [GROUP_FIVE];
        const baseRoute = server(stub);
        const route = async (reqRoute) => {
          const request = reqRoute.request();
          const url = new URL(request.url());
          if (url.pathname === '/api/system/default-guest-preferences') {
            await reqRoute.fulfill({
              json: { ...stub[url.pathname], showClientNicknames: nicknames }
            });
            return;
          }
          if (url.pathname === '/api/client-groups' && request.method() === 'GET') {
            if (!nicknames) {
              await reqRoute.fulfill({ status: 403, json: {} });
              return;
            }
            await reqRoute.fulfill({ json: [GROUP_FIVE] });
            return;
          }
          if (url.pathname === '/api/dashboard/batch') {
            const clientParam = url.searchParams.get('client');
            if (hiddenSent) batchClientsAfterHide.push(clientParam);
            const matches =
              clientParam === null || clientParam === 'all' || clientParam === GROUP_IP;
            await reqRoute.fulfill({
              json: {
                ...dashboardBatch(matches ? [makeBatchGroup()] : []),
                serviceOptions: [{ service: 'steam', count: 1 }],
                clientOptions: [GROUP_IP]
              }
            });
            return;
          }
          if (url.pathname === '/api/downloads/associations/batch' && request.method() === 'POST') {
            await reqRoute.fulfill({ json: {} });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: 'live' },
          route,
          tab: 'dashboard',
          shown: '.recent-downloads-panel .rdl-row'
        });
        try {
          await hub.handshakesReach(1);
          await page.evaluate(settle);
          await page.locator('.recent-downloads-panel button[aria-expanded]').first().click();
          await page.evaluate(settle);
          await page.getByText('Lab Group', { exact: true }).first().click();
          await page.evaluate(settle);

          nicknames = false;
          hiddenSent = true;
          hub.send('DefaultGuestPreferencesChanged', { key: 'showClientNicknames', value: false });
          await page.waitForTimeout(500);
          await page.evaluate(settle);

          if (batchClientsAfterHide.includes('group-5')) {
            issues.push('dashboard guest (nicknames turned off): sent raw client=group-5');
          }
          const noDownloadsCount = await page
            .locator('.recent-downloads-panel')
            .getByText(t('dashboard.downloadsPanel.emptyStates.noDownloads'), { exact: true })
            .count();
          if (noDownloadsCount > 0) {
            issues.push(
              'dashboard guest (nicknames turned off): showed No Downloads instead of falling back to all clients'
            );
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(issues, []);
    })
);

test(
  'a time range with a filter or search that hides every row shows no matches instead of blaming the time range',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const rangeTitle = t('downloads.tab.emptyRange.title');
      const rangeDesc = t('downloads.tab.emptyRange.description');
      const noMatches = t('ui.dropdown.noMatches');
      const periodText = t('dashboard.downloadsPanel.emptyStates.noDownloadsInPeriod', {
        period: t('dashboard.downloadsPanel.timeRanges.24h').toLowerCase()
      });

      // Downloads page (normal and retro): 24h range plus a search query that matches nothing.
      for (const view of ['normal', 'retro']) {
        const baseRoute = downloadsRoute({ '/api/dashboard/batch': dashboardBatch() });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/downloads/retro') {
            if (url.searchParams.get('search') !== 'zzzz-no-such-game') {
              issues.push(`${view} (24h + search): expected search=zzzz-no-such-game on request`);
            }
            await reqRoute.fulfill({ json: emptyRows(reqRoute.request().url()) });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_time_range: '24h',
            lancache_downloads_view_mode: view,
            lancache_downloads_search: 'zzzz-no-such-game'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await waitFor(async () => {
            const skeletons = await page.locator('main .skeleton-shimmer').count();
            return skeletons === 0;
          }, `${view}: expected loading placeholders to clear`);
          await page.evaluate(settle);

          if ((await page.getByText(rangeTitle, { exact: true }).count()) > 0) {
            issues.push(`${view} (24h + search): showed "${rangeTitle}"`);
          }
          if ((await page.getByText(rangeDesc, { exact: true }).count()) > 0) {
            issues.push(`${view} (24h + search): showed range advice "${rangeDesc}"`);
          }
          if ((await page.getByText(noMatches, { exact: true }).count()) !== 1) {
            issues.push(`${view} (24h + search): expected "${noMatches}" once`);
          }
        } finally {
          await context.close();
        }
      }

      // Dashboard RecentDownloadsPanel: 24h range with a service filter that leaves no rows.
      {
        const baseRoute = server({
          ...adminAnswers,
          '/api/dashboard/batch': dashboardBatch()
        });
        const route = async (reqRoute) => {
          const request = reqRoute.request();
          const url = new URL(request.url());
          if (url.pathname === '/api/dashboard/batch') {
            const service = url.searchParams.get('service');
            await reqRoute.fulfill({
              json: {
                ...dashboardBatch(service === 'xbox' ? [] : [makeBatchGroup()]),
                serviceOptions: [
                  { service: 'steam', count: 1 },
                  { service: 'xbox', count: 1 }
                ],
                clientOptions: [GROUP_IP]
              }
            });
            return;
          }
          if (url.pathname === '/api/downloads/associations/batch' && request.method() === 'POST') {
            await reqRoute.fulfill({ json: {} });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: '24h' },
          route,
          tab: 'dashboard',
          shown: '.recent-downloads-panel .rdl-row'
        });
        try {
          await page.evaluate(settle);
          await page.locator('.recent-downloads-panel button[aria-expanded]').first().click();
          await page.evaluate(settle);
          await page
            .locator('.ed-dropdown, .am-dropdown, [role="menu"]')
            .getByText('Xbox', { exact: true })
            .first()
            .click();
          await page
            .locator('.recent-downloads-panel .empty-state')
            .first()
            .waitFor({ state: 'visible' });
          await page.evaluate(settle);

          if (
            (await page
              .locator('.recent-downloads-panel')
              .getByText(periodText, { exact: true })
              .count()) > 0
          ) {
            issues.push(`dashboard panel (24h + service filter): showed "${periodText}"`);
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(issues, []);
    })
);

test(
  'a page past the end does not show an empty state while clamping back to page 1',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const emptyTexts = [
        t('downloads.tab.emptyRecorded'),
        t('ui.dropdown.noMatches'),
        t('downloads.tab.emptyRange.title')
      ];

      // Downloads page (normal and retro): turn to page 2, shrink to 1 item, hold the clamped page 1 read.
      for (const view of ['normal', 'retro']) {
        let shrunk = false;
        let heldPageOne = null;
        let pageOneClampRequested = false;
        const baseRoute = downloadsRoute({ '/api/dashboard/batch': dashboardBatch() });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/downloads/retro') {
            const pageNumber = Number(url.searchParams.get('page')) || 1;
            const pageSize = 20;
            if (!shrunk) {
              const items = Array.from({ length: pageNumber === 1 ? 20 : 1 }, (_, idx) =>
                makeDownloadItem((pageNumber - 1) * pageSize + idx + 1)
              );
              await reqRoute.fulfill({
                json: pageAnswer(reqRoute.request().url(), items, 21, pageNumber, pageSize)
              });
              return;
            }
            if (pageNumber === 2) {
              await reqRoute.fulfill({
                json: pageAnswer(reqRoute.request().url(), [], 1, 2, pageSize)
              });
              return;
            }
            pageOneClampRequested = true;
            heldPageOne = deferred();
            await heldPageOne.promise;
            await reqRoute.fulfill({
              json: pageAnswer(reqRoute.request().url(), [makeDownloadItem(1)], 1, 1, pageSize)
            });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_time_range: 'live',
            lancache_downloads_view_mode: view,
            lancache_downloads_items: '20',
            lancache_downloads_items_retro: '20'
          },
          route,
          tab: 'downloads',
          shown: '.downloads-header'
        });
        try {
          await hub.handshakesReach(1);
          await page
            .getByRole('button', { name: t('ui.pagination.goToPage', { page: 2 }), exact: true })
            .first()
            .click();
          await page
            .getByText('Paged Game 21', { exact: true })
            .first()
            .waitFor({ state: 'visible' });
          await page.evaluate(settle);

          shrunk = true;
          hub.send('DownloadHistoryChanged', {});
          await waitFor(
            () => pageOneClampRequested,
            `${view}: expected clamped page 1 request after page 2 returned totalItems=1`
          );

          for (const text of emptyTexts) {
            if ((await page.locator('main').getByText(text, { exact: true }).count()) > 0) {
              issues.push(
                `${view}: showed empty text "${text}" while clamped page 1 read was in flight`
              );
            }
          }
          heldPageOne?.resolve();
          await page
            .getByText('Paged Game 1', { exact: true })
            .first()
            .waitFor({ state: 'visible' });
        } finally {
          heldPageOne?.resolve();
          await context.close();
        }
      }

      // PrefillSessionsSection: turn to page 2, shrink to 1 session on refresh.
      {
        let shrunk = false;
        const pageRequests = [];
        const baseRoute = server({
          ...adminAnswers,
          '/api/dashboard/batch': dashboardBatch(),
          '/api/prefill-admin/sessions/active': [],
          '/api/prefill-admin/bans': [],
          '/api/system/prefill/persistent/list': [],
          '/api/system/schedules/scheduledPrefill/config': {
            version: 1,
            maxServiceRuntime: '04:00:00',
            stallTimeout: '00:30:00',
            persistenceMode: 'keepAcrossRestart',
            steam: { serviceId: 'Steam', persistenceMode: null, schedules: [] },
            epic: { serviceId: 'Epic', persistenceMode: null, schedules: [] },
            xbox: { serviceId: 'Xbox', persistenceMode: null, schedules: [] },
            battleNet: { serviceId: 'BattleNet', persistenceMode: null, schedules: [] },
            riot: { serviceId: 'Riot', persistenceMode: null, schedules: [] }
          }
        });
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (url.pathname === '/api/prefill-admin/sessions') {
            const pageNumber = Number(url.searchParams.get('page')) || 1;
            pageRequests.push({ pageNumber, shrunk });
            if (!shrunk) {
              const items =
                pageNumber === 1
                  ? Array.from({ length: 20 }, (_, idx) => makePrefillSession(idx + 1))
                  : [makePrefillSession(21)];
              await reqRoute.fulfill({
                json: { sessions: items, totalCount: 21, page: pageNumber, pageSize: 20 }
              });
              return;
            }
            if (pageNumber === 2) {
              await reqRoute.fulfill({
                json: { sessions: [], totalCount: 1, page: 2, pageSize: 20 }
              });
              return;
            }
            await reqRoute.fulfill({
              json: { sessions: [makePrefillSession(1)], totalCount: 1, page: 1, pageSize: 20 }
            });
            return;
          }
          if (
            url.pathname.endsWith('/history') &&
            url.pathname.startsWith('/api/prefill-admin/sessions/')
          ) {
            await reqRoute.fulfill({ json: [] });
            return;
          }
          await baseRoute(reqRoute);
        };
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'prefill-sessions' },
          route,
          tab: 'management',
          shown: '.prefill-pagination'
        });
        try {
          await hub.handshakesReach(1);
          await page
            .locator('.prefill-pagination')
            .getByRole('button', { name: t('ui.pagination.goToPage', { page: 2 }), exact: true })
            .click();
          await page.getByText('user-21', { exact: true }).first().waitFor({ state: 'visible' });
          await page.evaluate(settle);

          shrunk = true;
          hub.send('DaemonSessionTerminated', { sessionId: 'ended-session' });
          await page.waitForTimeout(400);
          await page.evaluate(settle);

          const noSessionsText = t('management.prefillSessions.noSessionsFound');
          if ((await page.getByText(noSessionsText, { exact: true }).count()) > 0) {
            issues.push(`prefill sessions: showed "${noSessionsText}" on page 2 with totalCount=1`);
          }
          const clampedPageOne = pageRequests.some(
            (entry) => entry.shrunk && entry.pageNumber === 1
          );
          if (!clampedPageOne) {
            issues.push(
              'prefill sessions: did not move back to page 1 when page 2 returned totalCount=1'
            );
          }
        } finally {
          await context.close();
        }
      }

      assert.deepEqual(issues, []);
    })
);
