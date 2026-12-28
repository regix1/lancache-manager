import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { FREE, SAVED } from './integration-sign-in-page.mjs';
import { dashboardAnswers, grafanaAnswers, SLACK_PX } from './live-refetch-harness.mjs';
import { loadedBatch, PIECES } from './loading-pieces-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  SESSION_ID,
  prefillAnswers,
  prefillSessionAnswers,
  steamHubRoute
} from './prefill-page.mjs';
import { countsRow } from './removal-managers.mjs';
import { themeToml } from './stored-theme-files.mjs';
import {
  answers,
  expandAll,
  GUEST_SESSION,
  managementCard,
  openTab,
  pickRow,
  waitFor,
  withGuest
} from './tab-page.mjs';
import { browserTest, builtAppOrigin, server, settle, translator } from './transpile-module.mjs';

const t = translator('en');
const SESSIONS = 'management.prefillSessions';
const SHIMMER = '.skeleton-shimmer';
const BATCH = '/api/dashboard/batch';
const GITHUB_LIST =
  'https://api.github.com/repos/regix1/lancache-manager/contents/community-themes';
const crossOrigin = { 'access-control-allow-origin': '*' };

/** Matches the element that holds exactly the text of `key`. */
const says = (key) => `text="${t(key)}"`;

/** The app's own requests, and the one theme file the community list names, of the theme `name`. */
export const themesPage = (name = 'Harbor') => {
  const app = server(makeStub());
  return async (route) =>
    new URL(route.request().url()).origin === builtAppOrigin
      ? app(route)
      : route.fulfill({ headers: crossOrigin, body: themeToml('harbor', name) });
};

/** Clicks the text of `key`: a card's title opens or closes it, a tab's label shows it. */
const press = (key) => (page) => page.getByText(t(key), { exact: true }).first().click();

/** Presses the game picker's button on the Prefill page. */
const openPicker = (page) => page.getByRole('button', { name: 'Select Apps' }).first().click();

const logCounts = (datasource, counted) => ({
  ...countsRow(false, 18250),
  datasource,
  logsPath: `/logs/${datasource}`,
  ...(!counted && { countFailed: true, serviceCounts: {} })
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
  cardHeight: { 1440: 216, 390: 272 },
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

/**
 * The views whose first read can fail, each as `checkRetryKeepsHeight` takes it; `boxes` and
 * `cardHeight` are by window width.
 */
export const VIEWS = {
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
    cardHeight: { 1440: 170, 390: 230 },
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
    cardHeight: { 1440: 321, 390: 520 }
  },
  'Session History': {
    ...sessionsRead,
    title: t(`${SESSIONS}.errors.loadHistory`),
    placeholder: says(`${SESSIONS}.loading`),
    cardHeight: { 1440: 429, 390: 608 },
    // While Live Sessions is open its own box reports the failure of this read.
    prepare: press(`${SESSIONS}.liveSessions`)
  },
  'Persistent Sessions': {
    ...sessionsRead,
    url: '/api/system/prefill/persistent/list',
    title: t(`${SESSIONS}.persistentSessions.errors.load`),
    placeholder: says(`${SESSIONS}.persistentSessions.loading`),
    cardHeight: { 1440: 264, 390: 372 },
    works: { json: [] },
    loaded: t(`${SESSIONS}.persistentSessions.noContainers`)
  },
  'Banned Users': {
    ...sessionsRead,
    url: '/api/prefill-admin/bans',
    title: t(`${SESSIONS}.errors.loadBans`),
    placeholder: says(`${SESSIONS}.bannedUsers.loadingBans`),
    cardHeight: { 1440: 264, 390: 424 },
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
    menu: {
      card: 'management.cache.title',
      item: 'management.cache.refreshCacheSize',
      posts: '/api/cache/size/scan'
    }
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

/**
 * Opens `tab` at `width` with `stored` in localStorage, and plays the view whose read is `url` (a
 * path of the app, or a whole URL of another site) through a first load that fails, a Retry that
 * fails too and a Retry that `works` answers, holding every read until the page has been measured.
 * `route` answers everything else, a stub or a route handler, but for the stored game scan: there is none.
 *
 * The first load draws `placeholder` (a selector); with `cardHeight`, in a card at least that tall.
 * While a Retry is out the error box titled `title` (a text or a RegExp) stays, no placeholder is
 * drawn and `measured` (by default the whole page) keeps one height. The answer that works draws the
 * text `loaded`.
 *
 * The failure stands in `boxes` boxes. While a read is out, from Retry, from the entry `item` of
 * the Actions menu on the card titled `card` (`menu`) or from `reload` (which starts one in some
 * other way), the button of each box looks busy, keeps its word and width, and sends nothing when
 * it is pressed. The menu's entry is disabled. With `again` the menu's read then fails over the
 * loaded card too, and the buttons are looked at during one more. An entry that starts work sends a
 * POST to `posts` (in `menu`) in place of the read; it counts and is held like one.
 *
 * `failing` is the answer of the failed reads, `prepare` changes the page before its box is looked
 * for, `onFailed` after the first failure, and `picture` gets the page at each step.
 */
export const checkRetryKeepsHeight = async (
  browser,
  {
    width,
    tab = 'management',
    shown = '.management-nav-container',
    stored = {},
    url,
    route,
    title,
    placeholder,
    cardHeight,
    failing = { status: 500, headers: { 'access-control-allow-origin': '*' }, json: {} },
    works,
    loaded,
    measured = 'html',
    boxes = 1,
    menu,
    again = false,
    reload,
    prepare = async () => undefined,
    onFailed = async () => undefined,
    picture = async () => undefined
  }
) => {
  let read = deferred();
  let reads = 0;
  const base = typeof route === 'function' ? route : server(route);
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored,
    route: async (request) => {
      const asked = new URL(request.request().url());
      // The Storage page announces a stored game scan in a line that fades later and takes its height along.
      if (asked.pathname === '/api/games/detect/cached')
        return request.fulfill({ json: { hasCachedResults: false } });
      const posted = request.request().method() === 'POST' && asked.pathname === menu?.posts;
      if (!posted && asked.pathname !== url && asked.href !== url) return base(request);
      reads += 1;
      return request.fulfill(await read.promise);
    },
    tab,
    shown
  });
  const box = page.locator('.alert', { hasText: title }).locator('visible=true').first();
  const drawn = page.locator(placeholder).locator('visible=true');
  const retries = page
    .locator('.alert', { hasText: title })
    .locator('visible=true')
    .locator('.alert-action button');
  /** What the Retry of every error box says, how wide it is and whether it looks busy. */
  const buttons = () =>
    retries.evaluateAll((all) =>
      all.map((button) => ({
        word: button.textContent.trim(),
        width: button.getBoundingClientRect().width,
        busy:
          button.getAttribute('aria-disabled') === 'true' &&
          button.querySelector('.btn-busy-content') !== null
      }))
    );
  const stop = () =>
    page.evaluate(() => {
      const heights = globalThis.watchedHeights_;
      globalThis.watchedHeights_ = null;
      return heights;
    });
  /** Notes each new height of `measured`, frame by frame, until `stop`. */
  const watch = () =>
    page.evaluate((selector) => {
      const heights = (globalThis.watchedHeights_ = []);
      const note = () => {
        if (globalThis.watchedHeights_ !== heights) return;
        // A dialog that `reload` closes and opens again is away for a moment.
        const height = globalThis.document.querySelector(selector)?.scrollHeight ?? heights.at(-1);
        if (heights.at(-1) !== height) heights.push(height);
        globalThis.requestAnimationFrame(note);
      };
      note();
    }, measured);
  try {
    await prepare(page);
    await drawn.first().waitFor();
    await page.evaluate(settle);
    assert.equal(await box.count(), 0, 'an error shows before the first read ends');
    if (cardHeight !== undefined) {
      const height = await page
        .locator('.group.themed-border-radius', { has: page.locator(placeholder) })
        .last()
        .evaluate((card) => card.getBoundingClientRect().height);
      assert.ok(height >= cardHeight, `the card is ${height} px tall while its first load is out`);
    }
    await picture(page, 'first-load');

    read.resolve(failing);
    await onFailed(page);
    await box.waitFor();
    await page.evaluate(settle);
    const idle = await buttons();
    assert.equal(idle.length, boxes, 'the number of error boxes');
    const pressRetry = () => box.getByRole('button', { name: t('common.retry') }).click();
    // An open menu closes when its button is off the screen, so the button is scrolled there before it is pressed.
    const press = (button) =>
      button.evaluate((element) => {
        element.scrollIntoView({ block: 'center', behavior: 'instant' });
        element.click();
      });
    // A closing menu stays drawn while it fades, and its entries do nothing.
    const menuGone = () =>
      waitFor(async () => (await page.locator('.am-dropdown').count()) === 0, 'the menu stayed');
    const openMenu = async () => {
      await menuGone();
      await press(
        managementCard(page, menu.card).getByRole('button', {
          name: t('management.actions.menuLabel'),
          exact: true
        })
      );
      return page
        .locator('.am-dropdown:not([data-closing])')
        .getByRole('button', { name: t(menu.item), exact: true });
    };
    const pressMenu = async () => {
      const sent = reads;
      const item = await openMenu();
      await item.evaluate((element) => element.click());
      await waitFor(() => reads > sent, 'the menu entry sent no read');
    };
    const play = async (name, start, ending) => {
      read = deferred();
      const sent = reads;
      await watch();
      await start();
      await waitFor(() => reads >= sent + 1, `${name} sent no read`);
      await page.waitForTimeout(400);
      assert.equal(reads, sent + 1, `${name} sent no read`);
      await picture(page, `${name}-${ending}`);
      const waiting = await stop();
      assert.equal(waiting.length, 1, `the page moved while ${name} was out: ${waiting}`);
      assert.equal(await box.isVisible(), true, 'the error box left');
      assert.equal(await drawn.count(), 0, 'the placeholder came back');
      assert.deepEqual(
        await buttons(),
        idle.map((button) => ({ ...button, busy: true })),
        `while ${name} is out, not every box looks busy with its word and width`
      );
      await retries.evaluateAll((all) => all.forEach((button) => button.click()));
      await page.waitForTimeout(100);
      assert.equal(reads, sent + 1, 'a second press sent another read');
      if (menu !== undefined) {
        const item = await openMenu();
        assert.equal(await item.isDisabled(), true, `the menu can read again while ${name} is out`);
        await page.keyboard.press('Escape');
        await menuGone();
      }
      await watch();
      const failureAnswered =
        ending === 'fails'
          ? page.waitForResponse((response) => {
              const asked = new URL(response.url());
              const posted =
                response.request().method() === 'POST' && asked.pathname === menu?.posts;
              return posted || asked.pathname === url || asked.href === url;
            })
          : null;
      read.resolve(ending === 'fails' ? failing : works);
      if (ending === 'works') await page.getByText(loaded, { exact: true }).first().waitFor();
      else await failureAnswered;
      await page.waitForTimeout(400);
      assert.equal(await box.isVisible(), ending === 'fails');
      const answered = await stop();
      if (ending === 'fails') assert.deepEqual(answered, waiting, 'the failure moved the page');
    };
    await play('Retry', pressRetry, 'fails');
    if (menu !== undefined) await play('the menu', pressMenu, 'fails');
    if (reload !== undefined) await play('the reload', () => reload(page), 'fails');
    await play('Retry', pressRetry, 'works');
    await picture(page, 'loaded');
    if (again) {
      // The note that the card loaded comes and goes above it, so no height is measured here.
      read = deferred();
      read.resolve(failing);
      await pressMenu();
      await box.waitFor();
      read = deferred();
      const sent = reads;
      await pressMenu();
      await waitFor(async () => {
        const state = await buttons();
        return state.length === idle.length && state.every(({ busy }) => busy);
      }, 'while the menu reads a loaded card again, not every box looks busy');
      await page.waitForTimeout(400);
      assert.deepEqual(
        (await buttons()).map(({ busy }) => busy),
        idle.map(() => true),
        'while the menu reads a loaded card again, not every box looks busy'
      );
      await retries.evaluateAll((all) => all.forEach((button) => button.click()));
      await page.waitForTimeout(100);
      assert.equal(reads, sent + 1, 'a second press over a loaded card sent another read');
      read.resolve(works);
    }
  } finally {
    await context.close();
  }
};

/** Finds the Management card whose title has the key `key`, for the `cards` of a view. */
export const titled = (key) => (page) => managementCard(page, key);

/** Finds the Dashboard widget whose heading has the key `key`, for the `cards` of a view. */
export const widget = (key) => (page) =>
  page.locator('.widget-card', { has: page.getByText(t(key), { exact: true }) }).last();

/** Finds the first element that matches `selector`, for the `cards` of a view. */
export const drawnAs = (selector) => (page) => page.locator(selector).first();

/** The view of a Management > Storage card that is open from the start, for `measureFirstRead`. */
export const storageCard = (url, title, stored, cards, stub = makeStub()) => ({
  stored: { 'management-active-section': 'storage', ...stored },
  url,
  route: stub,
  title: t(title),
  cards
});

/** The view of the datasource list, for `measureFirstRead`. */
export const datasourceList = storageCard(
  '/api/logs/positions',
  'management.datasources.errors.loadFailed',
  { 'management-datasources-expanded-v2': 'true' },
  { DatasourcesInfo: titled('management.datasources.title') }
);

/** The view of the eviction settings, for `measureFirstRead`. */
export const evictionSettings = storageCard(
  '/api/stats/eviction',
  'management.sections.data.evictionLoadError',
  { 'management-evicted-data-expanded-v2': 'true' },
  {
    'StorageSection, eviction settings': titled('management.sections.data.evictionSettingsHeading')
  }
);

/** The view of the Corruption card, for `measureFirstRead`. */
export const corruptionCard = storageCard(
  '/api/cache/corruption/cached',
  'management.corruption.errors.loadCachedData',
  { 'management-corruption-expanded': 'true' },
  { CorruptionManager: titled('management.corruption.title') }
);

/** The view of a guest's session settings on the Users page, for `measureFirstRead`. */
export const guestSettings = {
  tab: 'users',
  shown: '.split-view',
  url: `/api/user-preferences/session/${GUEST_SESSION}`,
  route: withGuest(),
  title: t('user.panes.prefs.loadFailed'),
  prepare: (page) => pickRow(page, t, t('activeSessions.filters.guest')),
  // The rows read these first and the pane second, and the pane shows once its own read ended.
  early: 2,
  cards: { SessionPreferences: drawnAs('.split-view-detail .session-pane .pane-body') }
};

/** The key that every text on the Integrations card of `platform` begins with. */
export const statusKey = (platform) => `management.sections.integrations.${platform}DaemonStatus`;

/** The view of the Epic or Xbox sign-in card, signed out, for `measureFirstRead`. */
export const signInCard = (platform) => {
  const url = `/api/${platform}/game-mappings/auth-status`;
  return {
    stored: { 'management-active-section': 'integrations' },
    url,
    route: { ...answers(), [url]: FREE },
    title: t(`${statusKey(platform)}.loadError`),
    prepare: expandAll,
    cards: { [`DaemonStatusCard, ${platform}`]: titled(`${statusKey(platform)}.title`) }
  };
};

/**
 * The view of the closed card of Integrations whose title has the key `key`, for
 * `measureFirstRead`. `json` answers its read of `url`, and `arrived` finds in the card what that
 * answer draws. A test of the open card adds `prepare: expandAll`.
 */
export const integrationCard = (key, url, route, json, arrived) => ({
  stored: { 'management-active-section': 'integrations' },
  url,
  route,
  answer: { json },
  arrived: (page) => arrived(managementCard(page, key)),
  cards: { [key]: titled(key) }
});

/** The closed Epic or Xbox card once it is signed in, with `changes` to the account that is read. */
export const signedIn = (platform, changes = {}) =>
  integrationCard(
    `${statusKey(platform)}.title`,
    `/api/${platform}/game-mappings/auth-status`,
    answers(),
    { ...SAVED, ...changes },
    (card) => card.getByText(t(`${statusKey(platform)}.connected`), { exact: true })
  );

/** The closed Battle.net or Riot card, which says whether Docker can run its prefill. */
export const dockerCard = (platform, dockerAvailable) =>
  integrationCard(
    `${statusKey(platform)}.title`,
    `/api/${platform}-daemon/status`,
    answers(),
    { dockerAvailable, activeSessions: 0 },
    (card) =>
      card.getByText(
        t(`${statusKey(platform)}.${dockerAvailable ? 'connected' : 'notConnected'}`),
        { exact: true }
      )
  );

/** The closed Grafana card with public or secured access, which then says the text `text`. */
export const grafanaCard = (requiresAuthentication, text) => {
  const url = '/api/metrics/security';
  const read = grafanaAnswers({ requiresAuthentication });
  return integrationCard(
    'management.grafana.title',
    url,
    { ...answers(), ...read },
    read[url],
    (card) => card.getByText(t(`management.grafana.${text}`), { exact: true })
  );
};

/**
 * The height of each of a view's `cards` while the read of `url` is out, and after `answer` came
 * for it and drew `arrived` (by default the error box titled `title`). The read numbered `early` is
 * answered at once, where another read has to end before the card shows.
 */
export const measureFirstRead = async (
  browser,
  {
    tab = 'management',
    shown = '.management-nav-container',
    stored = {},
    url,
    route,
    title,
    failing = { status: 500, json: {} },
    answer = failing,
    arrived = (page) => page.locator('.alert', { hasText: title }),
    prepare = async () => undefined,
    early = 0,
    cards
  },
  width
) => {
  const read = deferred();
  let asked = 0;
  const base = typeof route === 'function' ? route : server(route);
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored,
    tab,
    shown,
    route: async (request) => {
      if (new URL(request.request().url()).pathname !== url) return base(request);
      asked += 1;
      if (asked !== early) await read.promise;
      return request.fulfill(answer);
    }
  });
  try {
    await prepare(page);
    const measure = async () => {
      await page.evaluate(settle);
      const heights = {};
      for (const [place, card] of Object.entries(cards)) {
        await card(page).waitFor();
        heights[place] = (await card(page).boundingBox()).height;
      }
      return heights;
    };
    await waitFor(() => asked > 0 && asked >= early, `${url} was never asked for`);
    const loading = await measure();
    for (const [place, card] of Object.entries(cards))
      assert.ok(await card(page).locator(PIECES).count(), `${place} does not show that it loads`);
    const answered = arrived(page).locator('visible=true');
    assert.equal(await answered.count(), 0, `${url} was drawn before it was answered`);
    read.resolve();
    await answered.first().waitFor();
    return { loading, after: await measure() };
  } finally {
    await context.close();
  }
};

/**
 * One test for each view of `cards`, by name: what it measures is as high while its read is out as
 * after its answer, at the view's own `widths` or else at `usual`.
 */
export const checkLoadingHeights = (cards, usual) => {
  for (const [name, { widths = usual, ...view }] of Object.entries(cards))
    browserTest(`${name} is as high while it loads as when it is loaded`, async (browser) => {
      const wrong = [];
      for (const width of widths) {
        const { loading, after } = await measureFirstRead(browser, view, width);
        for (const [card, height] of Object.entries(after)) {
          if (Math.abs(loading[card] - height) > SLACK_PX)
            wrong.push(`${width} px: ${loading[card]} px while loading, ${height} px loaded`);
        }
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    });
};
