import { builtAppOrigin, declaredValue, fakeHub, settle } from './transpile-module.mjs';

const navigateToTab = declaredValue('src/utils/constants.ts', 'APP_EVENTS').NAVIGATE_TO_TAB;

/**
 * Asks the app to show `tab`, the way its own links between pages do, again until `shown()`
 * resolves true (the app listens for its tab links only once it has mounted), at most twenty
 * times, then settles. Without `shown` the link is sent once. Returns whether the tab showed.
 */
export const showTab = async (page, tab, shown = async () => true) => {
  let showed = false;
  for (let attempt = 0; attempt < 20 && !showed; attempt += 1) {
    await page.evaluate(
      ({ name, chosen }) =>
        globalThis.dispatchEvent(new globalThis.CustomEvent(name, { detail: { tab: chosen } })),
      { name: navigateToTab, chosen: tab }
    );
    showed = await shown();
  }
  await page.evaluate(settle);
  return showed;
};

/**
 * Opens one tab of the built app (run `npm run build` first) in Chromium, the way the browser tests
 * of the Users page and of Management reach it: at `width` by 900 (390 by 844 on a phone), in UTC,
 * dark, at `deviceScaleFactor` when one is given, in `language`, with `stored` written to
 * localStorage before the app boots, every request answered by `route` (a `server` handler from
 * `transpile-module.mjs`) and the download hub faked. It sends the app's tab link to `tab` with
 * `showTab` until an element matching `shown` (a selector) is on the page, or until `shown()` (a
 * function) resolves true, then settles. The caller closes the returned context; `hub` is the
 * faked hub.
 */
export const openTab = async (
  browser,
  { width, deviceScaleFactor, language, stored = {}, route, tab, shown }
) => {
  const context = await browser.newContext({
    viewport: { width, height: width < 640 ? 844 : 900 },
    deviceScaleFactor,
    timezoneId: 'UTC',
    colorScheme: 'dark'
  });
  await context.addInitScript(
    (entries) => {
      for (const [key, value] of Object.entries(entries)) {
        globalThis.localStorage.setItem(key, value);
      }
    },
    { lancache_language: language, ...stored }
  );
  const page = await context.newPage();
  await page.route('**/*', route);
  const hub = await fakeHub(page);
  await page.goto(`${builtAppOrigin}/`);
  const tabShown =
    typeof shown === 'string'
      ? () =>
          page
            .locator(shown)
            .first()
            .waitFor({ state: 'attached', timeout: 1500 })
            .then(
              () => true,
              () => false
            )
      : shown;
  if (!(await showTab(page, tab, tabShown))) {
    throw new Error(`the ${tab} tab never showed ${shown}`);
  }
  return { context, page, hub };
};

/** Opens the Users page with `openTab`'s options and waits for its list. */
export const openUsers = (browser, options) =>
  openTab(browser, { ...options, tab: 'users', shown: '.split-view ul.list-rows--items > li' });

/** Opens Management > Clients with `openTab`'s options and waits for its split view. */
export const openClients = (browser, options) =>
  openTab(browser, { ...options, tab: 'management', shown: '.clients-split' });

/**
 * On a phone, where a picked row covers the list with its pane, goes back to the list with the
 * Back to list button `translate` names; does nothing on a wide screen.
 */
export const showList = async (page, translate) => {
  const back = page.getByRole('button', { name: translate('user.panes.list.back'), exact: true });
  if (await back.isVisible()) {
    await back.click();
    await page.evaluate(settle);
  }
};

/**
 * Picks the split view's list row titled `title`, going back to the list first on a phone with
 * `showList` and `translate`, then settles.
 */
export const pickRow = async (page, translate, title) => {
  await showList(page, translate);
  await page
    .locator('.split-view li > button', { has: page.getByText(title, { exact: true }) })
    .first()
    .click();
  await page.evaluate(settle);
};

/**
 * The open Clients pane's rule rows that carry a menu, so a client pane's All traffic row, which
 * has none, is never one of them.
 */
export const menuRows = (page) =>
  page
    .locator('.split-view-detail .clients-exclusion-row')
    .filter({ has: page.locator('.btn-icon-square') });

/** One of `menuRows`: `row` is an index into them, or 'last'. */
export const menuRow = (page, row) =>
  row === 'last' ? menuRows(page).last() : menuRows(page).nth(row);

const ownSessionId = '7822aea4-66f6-4a1a-891c-3473a6fd64a5';

/** The main admin `answers` signs in as; its own session row on the Users page carries this title. */
export const adminName = 'uitest-admin';

const preferences = {
  selectedTheme: 'dark-default',
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  showDatasourceLabels: true
};

/**
 * The API answers, for `server`, of the Users page and Management > Clients with a Save bar in
 * every pane the split view checks pick: signed in as the main admin `adminName` with sign-in on,
 * its own session, guest access on, one prefill rule for any address and one nicknamed client
 * `uitest-desk`. The times are counted from the moment of the call.
 */
export const answers = () => {
  const now = Date.now();
  const at = (seconds) => new Date(now + seconds * 1000).toISOString();
  return {
    '/api/auth/status': {
      isAuthenticated: true,
      authenticationEnabled: true,
      accountMode: 'password',
      authenticationSetupRequired: false,
      sessionType: 'admin',
      sessionId: ownSessionId,
      accountId: 'account-admin',
      isMainAdmin: true,
      expiresAt: at(86400 * 20),
      guestAccessEnabled: true,
      guestDurationHours: 6,
      loginServices: [],
      incompleteLoginServices: [],
      ownerLoginServices: [],
      hasData: true,
      hasBeenInitialized: true,
      hasDataLoaded: true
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
      mode: 'embedded'
    },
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
    '/api/user-preferences': {
      ...preferences,
      refreshRate: null,
      refreshRateLocked: null,
      allowedTimeFormats: null
    },
    '/api/sessions': {
      sessions: [
        {
          id: ownSessionId,
          sessionType: 'admin',
          username: adminName,
          accountId: 'account-admin',
          accountDeleted: false,
          ipAddress: '192.168.1.20',
          userAgent:
            'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) ' +
            'Chrome/131.0.0.0 Safari/537.36',
          createdAt: at(-86400),
          lastSeenAt: at(-10),
          expiresAt: at(86400 * 20),
          isExpired: false,
          isRevoked: false,
          revokedAt: null,
          isCurrentSession: true,
          isSharedSession: false,
          signedOut: false,
          prefillEnabled: false,
          steamPrefillEnabled: false,
          epicPrefillEnabled: false,
          battlenetPrefillEnabled: false,
          riotPrefillEnabled: false,
          xboxPrefillEnabled: false
        }
      ],
      pagination: { totalPages: 1, totalCount: 1, page: 1 },
      historySessions: []
    },
    [`/api/user-preferences/session/${ownSessionId}`]: preferences,
    '/api/accounts': [
      {
        id: 'account-admin',
        username: adminName,
        role: 'admin',
        isMainAdmin: true,
        isDisabled: false,
        createdAtUtc: at(-86400 * 120),
        lastLoginAtUtc: at(-3600)
      }
    ],
    '/api/auth/guest/config': { durationHours: 6, isLocked: false },
    '/api/auth/guest/config/duration': {
      durationHours: 6,
      source: 'default',
      canEdit: true,
      envVarValue: 6
    },
    '/api/themes/preferences/guest': { themeId: 'dark-default' },
    '/api/themes': [],
    '/api/system/default-guest-refresh-rate': { refreshRate: 'STANDARD', locked: false },
    '/api/system/default-guest-preferences': {
      useLocalTimezone: true,
      useUtcTimezone: false,
      use24HourFormat: true,
      sharpCorners: false,
      disableTooltips: false,
      showDatasourceLabels: true,
      allowedTimeFormats: ['server-24h', 'server-12h', 'local-24h', 'local-12h', 'utc']
    },
    '/api/auth/guest/prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/epic-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/battlenet-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/riot-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/xbox-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/stats/exclusions': {
      ips: [],
      rules: [{ ip: '', mode: 'exclude', traffic: 'prefill', services: [] }],
      unmeasuredPrefillPlatforms: [],
      prefillRunAddresses: []
    },
    '/api/client-groups': [
      {
        id: 1,
        nickname: 'uitest-desk',
        separateMemberRows: false,
        createdAtUtc: at(-86400 * 10),
        memberIps: ['192.168.1.30']
      }
    ],
    '/api/stats/clients': []
  };
};
