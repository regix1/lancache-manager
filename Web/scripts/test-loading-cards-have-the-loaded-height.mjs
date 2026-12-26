import assert from 'node:assert/strict';
import { HELD, openIntegrations, PLATFORMS } from './integration-sign-in-page.mjs';
import {
  buildBatch,
  dashboardAnswers,
  schedulesAnswers,
  SLACK_PX
} from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { session } from './prefill-page.mjs';
import {
  checkLoadingHeights,
  datasourceList,
  dockerCard,
  drawnAs,
  evictionSettings,
  grafanaCard,
  guestSettings,
  signedIn,
  signInCard,
  statusKey,
  titled,
  VIEWS,
  widget
} from './retry-card.mjs';
import { answers, expandAll, managementCard, openTab, savedScan } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * Cards of the built app that take the height of the loaded card while they load, so the page does
 * not jump when the data arrives. A list has as many entries as its card draws loading rows. The
 * sign-in card's two buttons, Retry and the one that signs in, stand on one line on a wide window.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const SESSIONS = 'management.prefillSessions';
const ROW_PX = 1440;
/** The widths at which a session's row has one fixed height; on a phone its text decides that. */
const WIDE = [ROW_PX, 1100, 768];
/** The widths for a card whose height only its text's lines change. */
const PHONES = [ROW_PX, 390, 375, 320];
const loginKey = (platform) => `${statusKey(platform)}.loginButton`;

/** A dashboard with five services, whose sizes are small enough that no row wraps at 320 px. */
const fiveServices = () => {
  const batch = buildBatch({ servicesCount: 5 });
  const services = batch.services.map((service) => ({
    ...service,
    totalBytes: service.totalBytes / 32,
    totalCacheHitBytes: service.totalCacheHitBytes / 32,
    totalCacheMissBytes: service.totalCacheMissBytes / 32
  }));
  return { ...batch, services };
};

const signedOut = (platform) => {
  const view = signInCard(platform);
  return {
    ...view,
    answer: { json: view.route[view.url] },
    arrived: (page) => page.getByRole('button', { name: t(loginKey(platform)), exact: true })
  };
};

/** The open Epic or Xbox card once it is signed in, which its Logout button shows. */
const openSignedIn = (platform) => ({
  ...signedIn(platform),
  prepare: expandAll,
  arrived: (page) =>
    managementCard(page, `${statusKey(platform)}.title`).getByRole('button', {
      name: t(`${statusKey(platform)}.logout`),
      exact: true
    }),
  widths: PHONES
});

/** The open Battle.net or Riot card, which then says what Docker means for its prefill. */
const openDockerCard = (platform, dockerAvailable) => ({
  ...dockerCard(platform, dockerAvailable),
  prepare: expandAll,
  arrived: (page) =>
    managementCard(page, `${statusKey(platform)}.title`).getByText(
      t(`${statusKey(platform)}.docker${dockerAvailable ? 'Available' : 'Unavailable'}Desc`),
      { exact: true }
    ),
  widths: PHONES
});

/** A card of `VIEWS` titled `key`, answered with `json`, which makes it draw the text `text`. */
const filled = (name, key, json, text) => ({
  ...VIEWS[name],
  answer: { json },
  arrived: (page) => managementCard(page, key).getByText(text, { exact: true }),
  cards: { [name]: titled(key) }
});

const many = (count, make) => Array.from({ length: count }, (_, index) => make(index));
const [storedSession] = VIEWS['Session History'].works.json.sessions;
const [ban] = VIEWS['Banned Users'].works.json;

/** The sign-in card of Management > Settings, which then says the status `status`. */
const signInStatus = (changes, status) => {
  const url = '/api/auth/status';
  const key = 'management.sections.settings.apiAuth';
  const json = { ...answers()[url], ...changes };
  return {
    stored: { 'management-active-section': 'settings' },
    url,
    route: { ...answers(), [url]: json },
    answer: { json },
    arrived: (page) =>
      managementCard(page, key).getByText(t(`management.auth.status.${status}`), { exact: true }),
    prepare: expandAll,
    // The app needs the first answer to draw a page. The card reads the status again when it opens.
    early: 1,
    cards: { AuthenticationManager: titled(key) }
  };
};

/** Cache Growth on a Dashboard that shows `range`, which then says the text `text`. */
const cacheGrowth = (range, snapshot, text) => {
  const { url, route, works } = VIEWS['Service Analytics'];
  const card = widget('widgets.cacheGrowthTrend.title');
  return {
    tab: 'dashboard',
    shown: '.dashboard-analytics-row',
    stored: { lancache_time_range: range },
    url,
    route,
    answer: {
      json: { ...works.json, cacheSnapshot: { ...works.json.cacheSnapshot, ...snapshot } }
    },
    arrived: (page) => card(page).getByText(t(`widgets.cacheGrowthTrend.${text}`), { exact: true }),
    cards: { CacheGrowthTrend: card }
  };
};

/** Each card by name, with `widths` when other widths than the usual ones count. */
const CARDS = {
  'the Epic sign-in card': signedOut('epic'),
  'the Xbox sign-in card': signedOut('xbox'),
  'the Epic card, signed in': openSignedIn('epic'),
  'the Xbox card, signed in': openSignedIn('xbox'),
  'the Battle.net card': openDockerCard('battlenet', true),
  'the Battle.net card without Docker': openDockerCard('battlenet', false),
  'the Riot card': openDockerCard('riot', true),
  'the Riot card without Docker': openDockerCard('riot', false),
  'the Grafana card': {
    ...grafanaCard(false, 'accessMode'),
    prepare: expandAll,
    widths: PHONES
  },
  'Service Analytics': {
    tab: 'dashboard',
    shown: '.dashboard-analytics-row',
    url: '/api/dashboard/batch',
    route: dashboardAnswers(),
    answer: { json: fiveServices() },
    arrived: drawnAs('.service-chart-panel .service-analytics-body'),
    cards: { ServiceAnalyticsChart: drawnAs('.service-chart-panel') }
  },
  'the datasource list': {
    ...datasourceList,
    answer: { json: [{ datasource: 'default', position: 100, totalLines: 100, enabled: true }] },
    arrived: (page) =>
      managementCard(page, 'management.datasources.title').getByText('/logs', { exact: true })
  },
  'Log Removal': {
    ...filled(
      'Log Removal',
      'management.logRemoval.title',
      // A short count, so the datasource's row does not wrap at 320 px.
      [{ ...VIEWS['Log Removal'].works.json[0], serviceCounts: { steam: 12 } }],
      t('management.batchSelect.selectAll')
    ),
    widths: [...WIDE, 390, 360, 320]
  },
  'the eviction settings card': {
    ...evictionSettings,
    answer: { json: { evictedDataMode: 'show', evictionScanNotifications: true } },
    arrived: (page) => page.locator('.eviction-mode-option')
  },
  'Live Sessions': {
    ...filled(
      'Live Sessions',
      `${SESSIONS}.liveSessions`,
      { sessions: [], totalCount: 0, page: 1, pageSize: 20 },
      'live-user'
    ),
    // The card reads the live ones and the stored ones together, and shows them once both are in.
    route: {
      ...VIEWS['Live Sessions'].route,
      '/api/prefill-admin/sessions/active': many(4, (index) => ({
        ...session(),
        id: `live-${index}`,
        username: 'live-user',
        isPersistent: false
      }))
    },
    widths: WIDE
  },
  'Persistent Sessions': {
    ...filled(
      'Persistent Sessions',
      `${SESSIONS}.persistentSessions.title`,
      schedulesAnswers('dark-default')['/api/system/prefill/persistent/list'],
      'Steam'
    ),
    widths: WIDE
  },
  'Session History': {
    ...filled(
      'Session History',
      `${SESSIONS}.sessionHistory`,
      {
        sessions: many(5, (index) => ({
          ...storedSession,
          id: index + 1,
          sessionId: `history-${index}`
        })),
        totalCount: 5,
        page: 1,
        pageSize: 20
      },
      storedSession.username
    ),
    widths: WIDE
  },
  'Banned Users': {
    ...filled(
      'Banned Users',
      `${SESSIONS}.bannedUsers.title`,
      many(3, (index) => ({ ...ban, id: index + 1 })),
      ban.username
    ),
    widths: WIDE
  },
  'the session settings of a guest': {
    ...guestSettings,
    answer: { json: guestSettings.route[guestSettings.url] },
    arrived: (page) => page.locator('.split-view-detail .user-settings-field-row')
  },
  'Theme Management': {
    stored: { 'management-active-section': 'preferences' },
    url: '/api/themes',
    route: answers(),
    answer: { json: [] },
    arrived: (page) => page.locator('.theme-slider').getByRole('slider'),
    cards: { ThemeManager: titled('management.themes.title') }
  },
  'Disk Cache Management': filled(
    'Disk Cache Management',
    'management.cache.title',
    savedScan,
    String(savedScan.totalFiles)
  ),
  'the sign-in card of Settings, signed in': signInStatus({}, 'authenticated'),
  'the sign-in card of Settings, with authentication off': signInStatus(
    { authenticationEnabled: false },
    'disabled'
  ),
  'Cache Growth in the Live range': cacheGrowth('live', {}, 'liveRangeTitle'),
  'Cache Growth in a 7 day range': cacheGrowth(
    '7d',
    { hasData: true, startUsedSize: 800e9, endUsedSize: 850e9, snapshotCount: 2 },
    'increased'
  )
};

checkLoadingHeights(CARDS, [...WIDE, 390, 320]);

browserTest('the Theme tab gives no number of themes before it has read them', async (browser) => {
  const { stored, url, route, answer } = CARDS['Theme Management'];
  const held = heldRoute(server(route), { hold: under(url) });
  const { context, page } = await openTab(browser, {
    width: ROW_PX,
    language: 'en',
    stored,
    tab: 'management',
    shown: '.management-nav-container',
    route: held.route
  });
  try {
    const card = managementCard(page, 'management.themes.title');
    const kinds = `${t('management.themes.system')}|${t('management.themes.custom')}`;
    const numbers = async () =>
      (await card.innerText()).match(new RegExp(`\\d+ (${kinds})`, 'g')) ?? [];
    await card.getByText(t('management.themes.loadingThemes'), { exact: true }).waitFor();
    assert.deepEqual(await numbers(), [], 'the numbers shown while the themes load');
    await held.release(server({ ...route, [url]: answer.json }));
    await card.locator('.theme-slider').getByRole('slider').waitFor();
    const read = await numbers();
    assert.equal(read.length, 2, `the numbers of system and custom themes, got ${read}`);
    assert.notEqual(parseInt(read[0], 10), 0, 'the built-in themes are counted');
  } finally {
    await context.close();
  }
});

browserTest('Retry and the login button of a sign-in card stand on one line', async (browser) => {
  const wrong = [];
  for (const platform of ['Epic', 'Xbox']) {
    const { context, page } = await openIntegrations(browser, ROW_PX, {
      [`GET ${PLATFORMS[platform].status}`]: (route) => route.fulfill({ json: HELD })
    });
    try {
      const key = platform.toLowerCase();
      const card = managementCard(page, `${statusKey(key)}.title`);
      const middle = async (label) => {
        const button = card.getByRole('button', { name: t(label), exact: true });
        await button.waitFor();
        await page.evaluate(settle);
        const { y, height } = await button.boundingBox();
        return y + height / 2;
      };
      const apart = Math.abs((await middle('common.retry')) - (await middle(loginKey(key))));
      if (apart > SLACK_PX) wrong.push(`${platform}: ${apart} px apart in height`);
    } finally {
      await context.close();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
