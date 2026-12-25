import test, { describe } from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { dashboardAnswers } from './live-refetch-harness.mjs';
import { loadedBatch } from './loading-pieces-harness.mjs';
import {
  SESSION_ID,
  prefillAnswers,
  prefillSessionAnswers,
  steamHubRoute
} from './prefill-page.mjs';
import { checkRetryKeepsHeight } from './retry-card.mjs';
import { answers } from './tab-page.mjs';
import { builtAppOrigin, server, translator, withBrowser } from './transpile-module.mjs';

/**
 * Retry on an error box whose first load failed keeps the box and the page's height until the read
 * answers, so what stands below stays where it is. The first load still draws its placeholder.
 * While the read is out, from Retry or from a menu, the Retry of every box of that read looks busy
 * and a second press sends nothing. Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const SESSIONS = 'management.prefillSessions';
const SHIMMER = '.skeleton-shimmer';
const BATCH = '/api/dashboard/batch';
const GITHUB_LIST =
  'https://api.github.com/repos/regix1/lancache-manager/contents/community-themes';
const THEME_FILE = [
  '[meta]',
  'name = "Harbor"',
  'id = "harbor"',
  'version = "1.0.0"',
  'isDark = true',
  '[colors]',
  'primaryColor = "#00aa88"',
  'bgPrimary = "#101018"',
  'bgSecondary = "#181824"',
  'textPrimary = "#f0f0f0"'
].join('\n');
const crossOrigin = { 'access-control-allow-origin': '*' };

/** Matches the element that holds exactly the text of `key`. */
const says = (key) => `text="${t(key)}"`;

/** The app's own requests, and the one theme file the community list names. */
const themesPage = () => {
  const app = server(makeStub());
  return async (route) =>
    new URL(route.request().url()).origin === builtAppOrigin
      ? app(route)
      : route.fulfill({ headers: crossOrigin, body: THEME_FILE });
};

/** Clicks the text of `key`: a card's title opens or closes it, a tab's label shows it. */
const press = (key) => (page) => page.getByText(t(key), { exact: true }).first().click();

/** Presses the game picker's button on the Prefill page. */
const openPicker = (page) => page.getByRole('button', { name: 'Select Apps' }).first().click();

const logCounts = (datasource, counted) => ({
  datasource,
  logsPath: `/logs/${datasource}`,
  logsWritable: true,
  logsDiskFull: false,
  enabled: true,
  countFailed: !counted,
  countQueued: false,
  serviceCounts: counted ? { steam: 18250 } : {},
  unreadableLogs: []
});

const sessionRow = {
  id: 1,
  sessionId: 'history-1',
  containerName: 'prefill-steam-1',
  status: 'Canceled',
  isAuthenticated: false,
  createdAtUtc: '2026-12-01T10:00:00Z',
  endedAtUtc: '2026-12-01T11:00:00Z',
  expiresAtUtc: '2026-12-01T12:00:00Z',
  isLive: false,
  platform: 'Steam',
  username: 'harbor-user'
};
const sessionsRead = {
  stored: { 'management-active-section': 'prefill-sessions' },
  url: '/api/prefill-admin/sessions',
  route: prefillSessionAnswers(),
  works: { json: { sessions: [sessionRow], totalCount: 1, page: 1, pageSize: 20 } },
  loaded: sessionRow.username,
  // This Refresh reads the lists of all four cards again, and the empty ones show that they load.
  // So only the card with the box is measured.
  menu: { card: `${SESSIONS}.liveSessions`, item: 'common.refresh' },
  again: true,
  measured: '.group.themed-border-radius:has(.alert)'
};
const logCountsRead = {
  stored: {
    'management-active-section': 'storage',
    'management-log-removal-expanded': 'true'
  },
  url: '/api/logs/service-counts/by-datasource',
  route: makeStub(),
  placeholder: says('management.logRemoval.loading.scanning'),
  cardHeight: 240,
  works: { json: [logCounts('default', true), logCounts('lan2', true)] },
  loaded: t('management.batchSelect.selectAll'),
  menu: { card: 'management.logRemoval.title', item: 'common.refresh' },
  again: true
};

const batch = loadedBatch()[BATCH];
const lanParty = {
  id: 7,
  name: 'Harbor LAN',
  description: null,
  colorIndex: 1,
  startTimeUtc: '2026-12-01T10:00:00Z',
  endTimeUtc: '2026-12-02T10:00:00Z',
  createdAtUtc: '2026-11-01T10:00:00Z',
  updatedAtUtc: null
};

const flatLine = { data: [], trend: 'stable' };

/** A dashboard whose batch answers without the sections its cards draw from; one Retry each. */
const dashboardCard = (title) => ({
  tab: 'dashboard',
  shown: '.dashboard-analytics-row',
  url: BATCH,
  route: dashboardAnswers(),
  title: t(title),
  placeholder: SHIMMER,
  failing: {
    json: {
      ...dashboardAnswers()[BATCH],
      clients: null,
      services: null,
      recentDownloads: null
    }
  },
  works: {
    json: {
      ...batch,
      sparklines: {
        bandwidthSaved: flatLine,
        cacheHitRatio: flatLine,
        totalServed: flatLine,
        addedToCache: flatLine,
        period: 'live'
      },
      cache: dashboardAnswers()[BATCH].cache,
      hourlyActivity: {
        hours: [],
        peakHour: 0,
        totalDownloads: 0,
        totalBytesServed: 0,
        daysInPeriod: 1,
        period: 'live'
      },
      cacheSnapshot: {
        hasData: false,
        startUsedSize: 0,
        endUsedSize: 0,
        averageUsedSize: 0,
        totalCacheSize: 0,
        snapshotCount: 0,
        isEstimate: false,
        nextSnapshotUtc: null
      }
    }
  },
  loaded: batch.recentDownloads.groups[0].name
});

const VIEWS = {
  'Log Removal': { ...logCountsRead, title: t('management.logRemoval.errors.loadFailed') },
  'Log Removal, two datasources': {
    ...logCountsRead,
    title: t('management.logRemoval.errors.countFailedTitle'),
    failing: { json: [logCounts('default', false), logCounts('lan2', false)] },
    boxes: { 1440: 2, 390: 2 },
    onFailed: async (page) => {
      for (const name of ['/logs/default', '/logs/lan2']) {
        await page.getByText(name, { exact: true }).locator('visible=true').first().click();
      }
    }
  },
  'Community Themes': {
    stored: { 'management-active-section': 'preferences' },
    url: GITHUB_LIST,
    route: themesPage(),
    title: t('management.themes.errors.failedToLoadCommunity'),
    placeholder: says('management.themes.community.loading'),
    cardHeight: 170,
    prepare: press('management.themes.community.title'),
    works: { headers: crossOrigin, json: [{ name: 'harbor.toml', type: 'file' }] },
    loaded: 'Harbor',
    menu: {
      card: 'management.themes.community.title',
      item: 'management.themes.community.refresh'
    }
  },
  'Live Sessions': {
    ...sessionsRead,
    title: t(`${SESSIONS}.errors.loadSessions`),
    placeholder: says(`${SESSIONS}.loadingSessions`),
    cardHeight: 460
  },
  'Session History': {
    ...sessionsRead,
    title: t(`${SESSIONS}.errors.loadHistory`),
    placeholder: says(`${SESSIONS}.loading`),
    cardHeight: 600,
    // While Live Sessions is open its own box reports the failure of this read.
    prepare: press(`${SESSIONS}.liveSessions`)
  },
  'Persistent Sessions': {
    ...sessionsRead,
    url: '/api/system/prefill/persistent/list',
    title: t(`${SESSIONS}.persistentSessions.errors.load`),
    placeholder: says(`${SESSIONS}.persistentSessions.loading`),
    cardHeight: 230,
    works: { json: [] },
    loaded: t(`${SESSIONS}.persistentSessions.noContainers`)
  },
  'Banned Users': {
    ...sessionsRead,
    url: '/api/prefill-admin/bans',
    title: t(`${SESSIONS}.errors.loadBans`),
    placeholder: says(`${SESSIONS}.bannedUsers.loadingBans`),
    cardHeight: 370,
    works: {
      json: [
        {
          id: 1,
          username: 'banned-harbor',
          bannedAtUtc: '2026-12-01T10:00:00Z',
          isLifted: false,
          isActive: true
        }
      ]
    },
    loaded: 'banned-harbor'
  },
  'Disk Cache Management': {
    stored: {
      'management-active-section': 'storage',
      'management-disk-cache-expanded': 'true'
    },
    url: '/api/cache/size',
    route: makeStub(),
    title: t('management.cache.cacheSizeError'),
    placeholder: says('management.cache.calculatingSize'),
    works: { json: { available: false } },
    loaded: t('management.cache.clickScanToCalculate'),
    menu: { card: 'management.cache.title', item: 'management.cache.refreshCacheSize' }
  },
  'the Users page': {
    tab: 'users',
    shown: '.split-view',
    url: '/api/sessions',
    route: answers(),
    title: t('activeSessions.initialLoadFailed'),
    // The list and the pane beside it each say that this read failed; a phone shows the list.
    boxes: { 1440: 2, 390: 1 },
    placeholder: SHIMMER,
    works: { json: answers()['/api/sessions'] },
    loaded: answers()['/api/sessions'].sessions[0].username
  },
  'the Clients page': {
    tab: 'clients',
    shown: '.clients-well',
    url: BATCH,
    route: dashboardAnswers(),
    title: t('clients.loadFailed'),
    placeholder: SHIMMER,
    works: { json: batch },
    loaded: '10.0.0.1'
  },
  'Service Analytics': dashboardCard('dashboard.serviceAnalytics.loadFailed'),
  'Recent Downloads': dashboardCard('dashboard.downloadsPanel.loadFailed'),
  'six failed Dashboard cards': {
    ...dashboardCard('dashboard.serviceAnalytics.loadFailed'),
    title: new RegExp(
      [
        'dashboard.serviceAnalytics',
        'dashboard.downloadsPanel',
        'dashboard.topClients',
        'widgets.bandwidthTrend',
        'widgets.peakUsageHours',
        'widgets.cacheGrowthTrend'
      ]
        .map((card) => t(`${card}.loadFailed`))
        .join('|')
    ),
    boxes: { 1440: 6, 390: 6 }
  },
  'the Dashboard whose whole batch failed': {
    ...dashboardCard('dashboard.errors.loadFailed'),
    failing: { status: 500, json: {} }
  },
  'Event Compare': {
    ...dashboardCard('widgets.eventCompare.errors.load'),
    url: '/api/dashboard/event-compare',
    route: { ...dashboardAnswers(), '/api/events': [lanParty] },
    placeholder: `.dash-line-chart-placeholder >> ${says('common.loading')}`,
    failing: { status: 500, json: {} },
    prepare: press('widgets.eventCompare.title'),
    works: { json: { bucketMinutes: 5, elapsedMinutes: [], series: [] } },
    loaded: t('widgets.eventCompare.noDataTitle')
  },
  'the game picker': {
    tab: 'prefill',
    shown: '.prefill-log-card',
    stored: { 'lancache-selected-service': 'steam' },
    url: `/api/steam-daemon/sessions/${SESSION_ID}/games`,
    route: steamHubRoute(server({ ...prefillAnswers(), '/api/prefill-admin/cache': [] })),
    title: t('prefill.log.failedLoadLibrary'),
    placeholder: `[role="dialog"] ${SHIMMER}`,
    measured: '[role="dialog"]',
    prepare: openPicker,
    works: { json: [{ appId: 730, name: 'Harbor Quest' }] },
    loaded: 'Harbor Quest',
    // Opened again after a failure, the picker reads the library again.
    reload: async (page) => {
      const dialog = page.locator('[role="dialog"]');
      await dialog.getByRole('button', { name: t('common.cancel'), exact: true }).click();
      await dialog.waitFor({ state: 'detached' });
      await openPicker(page);
    }
  }
};

// Each case waits on its own page most of the time, so three run side by side.
describe('Retry moves nothing until it answers', { ...runsIfPlaywright, concurrency: 3 }, () => {
  for (const [name, view] of Object.entries(VIEWS)) {
    for (const width of [1440, 390]) {
      test(`${name}, ${width} px`, () =>
        withBrowser((browser) =>
          checkRetryKeepsHeight(browser, { ...view, width, boxes: view.boxes?.[width] })
        ));
    }
  }
});
