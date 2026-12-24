import assert from 'node:assert/strict';
import test from 'node:test';
import { turnOnDemo } from './downloads-demo.mjs';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { answers, openSection, openTab, sectionToggle } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Demo Mode shows made-up figures only. Management must then draw nothing the server stored about
 * its people and machines: no banned user, no always-on container, no run history, no client
 * address and no Steam, Epic or Xbox account name. Each place is opened with Demo Mode off, where
 * the stored value is on screen, and again after Demo Mode was turned on in Settings. Opens the
 * built app (run `npm run build` first) in Chromium, with every request answered here. Runs only
 * with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.
 */

const t = translator('en');
const BANNED = 'banned-player';
const RUN_OWNER = 'history-owner';
const CLIENT_ADDRESS = '10.44.55.66';
const STEAM_ACCOUNT = 'steam-account-name';
const EPIC_ACCOUNT = 'epic-account-name';
const XBOX_ACCOUNT = 'xbox-account-name';
const SESSIONS = 'management.prefillSessions';
const INTEGRATIONS = 'management.sections.integrations';

const signedIn = {
  isAuthenticated: true,
  canManage: true,
  canSignIn: true,
  canLogout: true,
  canRecover: false,
  canCancel: false,
  ownershipReason: null
};

const storedAnswers = () => ({
  ...schedulesAnswers('dark-default'),
  ...answers(),
  '/api/steam-auth/status': { ...signedIn, mode: 'authenticated', username: STEAM_ACCOUNT },
  '/api/epic/game-mappings/auth-status': {
    ...signedIn,
    displayName: EPIC_ACCOUNT,
    lastCollectionUtc: null,
    gamesDiscovered: 0
  },
  '/api/xbox/game-mappings/auth-status': {
    ...signedIn,
    displayName: XBOX_ACCOUNT,
    lastCollectionUtc: null,
    gamesDiscovered: 0,
    loginInProgress: false,
    expiresAtUtc: null
  },
  '/api/prefill-admin/bans': [
    {
      id: 1,
      username: BANNED,
      platform: 'Steam',
      bannedAtUtc: '2026-11-11T18:05:16Z',
      isActive: true,
      bannedBy: 'admin',
      banReason: 'shared the login'
    }
  ],
  '/api/prefill-admin/sessions': { sessions: [], totalCount: 0, page: 1, pageSize: 20 },
  '/api/system/schedules/history': {
    items: [
      {
        id: 1,
        operationId: 'run-1',
        serviceKey: 'cacheReconciliation',
        status: 'completed',
        trigger: 'manual',
        actorKind: 'account',
        accountId: 'account-admin',
        username: RUN_OWNER,
        startedAt: '2026-12-20T10:00:00Z',
        completedAt: '2026-12-20T10:01:00Z',
        workerStarted: true
      }
    ],
    page: 1,
    pageSize: 20,
    totalCount: 1,
    totalPages: 1
  },
  '/api/stats/clients': [
    {
      clientIp: CLIENT_ADDRESS,
      totalCacheHitBytes: 1000,
      totalCacheMissBytes: 1000,
      totalBytes: 2000,
      cacheHitPercent: 50,
      totalDownloads: 1,
      lastActivityUtc: '2026-12-20T10:00:00Z'
    }
  ]
});

/** The page's text of the locale key `key`. */
const reads = (key) => (page) => page.getByText(t(key), { exact: true });
/** The status line of an open account card; the status chip of a closed card is no paragraph. */
const statusLine = (key) => (page) =>
  page.locator('p').filter({ hasText: new RegExp(`^${t(key)}$`) });

/**
 * Each place: its Management section, the card that holds it, what the page draws from the
 * server's answer, and what it draws in Demo Mode in its place.
 */
const PLACES = {
  'the ban list': {
    section: 'prefillSessions',
    card: `${SESSIONS}.bannedUsers.title`,
    stored: (page) => page.getByText(BANNED),
    inDemo: reads(`${SESSIONS}.bannedUsers.noBannedUsers`)
  },
  'the always-on containers': {
    section: 'prefillSessions',
    card: `${SESSIONS}.persistentSessions.title`,
    stored: (page) =>
      page.getByText(t(`${SESSIONS}.persistentSessions.status.authenticated`), { exact: true }),
    inDemo: reads(`${SESSIONS}.persistentSessions.noContainers`)
  },
  'the run history of Schedules': {
    section: 'schedules',
    card: 'management.schedules.history.title',
    stored: (page) => page.getByText(RUN_OWNER),
    inDemo: reads('management.schedules.history.empty')
  },
  'the client addresses': {
    section: 'clients',
    stored: (page) => page.getByText(CLIENT_ADDRESS),
    inDemo: (page) => page.locator('.clients-split')
  },
  'the Steam account name': {
    section: 'integrations',
    card: `${INTEGRATIONS}.steamCard.title`,
    stored: (page) => page.getByText(STEAM_ACCOUNT),
    inDemo: statusLine('management.steamAuth.steamUser')
  },
  'the Epic account name': {
    section: 'integrations',
    card: `${INTEGRATIONS}.epicDaemonStatus.title`,
    stored: (page) => page.getByText(EPIC_ACCOUNT),
    inDemo: statusLine(`${INTEGRATIONS}.epicDaemonStatus.connected`)
  },
  'the Xbox account name': {
    section: 'integrations',
    card: `${INTEGRATIONS}.xboxDaemonStatus.title`,
    stored: (page) => page.getByText(XBOX_ACCOUNT),
    inDemo: statusLine(`${INTEGRATIONS}.xboxDaemonStatus.connected`)
  }
};

/** Opens the place's section, and its card when the card is closed. */
const openPlace = async (page, { section, card }) => {
  await openSection(page, section);
  if (!card) return;
  const toggle = sectionToggle(page, card);
  await toggle.waitFor({ timeout: 5000 });
  if ((await toggle.getAttribute('aria-expanded')) === 'false') await toggle.click();
  await page.evaluate(settle);
};

for (const [name, place] of Object.entries(PLACES))
  test(
    `with Demo Mode on, Management does not show ${name} the server stored`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    () =>
      withBrowser(async (browser) => {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'settings' },
          route: server(storedAnswers()),
          tab: 'management',
          shown: 'text=Demo Mode'
        });
        try {
          const stored = place.stored(page).filter({ visible: true }).first();
          await openPlace(page, place);
          await stored.waitFor({ timeout: 5000 });

          await openSection(page, 'settings');
          await turnOnDemo(page);
          await openPlace(page, place);
          // A page that still reads the server draws the answer once its requests have ended.
          await page.waitForLoadState('networkidle');
          await page.evaluate(settle);
          assert.equal(
            await stored.isVisible(),
            false,
            `Demo Mode is on and Management still shows ${name}`
          );
          assert.ok(
            await place.inDemo(page).filter({ visible: true }).first().isVisible(),
            `Demo Mode is on and nothing stands in the place of ${name}`
          );
        } finally {
          await context.close();
        }
      })
  );
