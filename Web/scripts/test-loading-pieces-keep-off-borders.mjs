import assert from 'node:assert/strict';
import test from 'node:test';
import { cachedDetection, makeStub } from './count-dialog-harness.mjs';
import {
  cachedCorruptionScan,
  client,
  dashboardBatch,
  game,
  LOADING_HEIGHTS,
  makeBaseStub,
  schedulesAnswers,
  SLACK_PX,
  snapshot,
  source
} from './live-refetch-harness.mjs';
import {
  apiGet,
  base,
  leastRoom,
  LIVE,
  loadedBatch,
  MARK,
  markLoaded,
  PIECES,
  reach,
  readLoaded,
  readLoading,
  under
} from './loading-pieces-harness.mjs';
import {
  loginButton,
  prefillAnswers,
  prefillSessionAnswers,
  runningRun,
  runningSession,
  session,
  SESSION_ID,
  signInRoute,
  steamHubRoute,
  makeChallenge,
  submitSteamPhoneStep
} from './prefill-page.mjs';
import { removeCounterStrike } from './remove-dialog-page.mjs';
import { answers, nextRead, resize, sectionIds, sectionToggle, waitFor } from './tab-page.mjs';
import { operationRunRow, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, holds
// the answers each loading state waits on, and measures every loading piece (skeleton, spinner,
// progress bar) against the box it is drawn in: the nearest ancestor that draws a border or a
// fill. While something loads, no piece sits closer to that box's edge than FLOOR_PX on any side,
// and where the state's loaded answer is known, no closer to the box's inline-start edge than the
// loaded content of the same box starts, and no closer to any edge than the loaded rows' content
// does. Every listed state is reached and measured, except the setup steps that draw no loading
// piece. Every width the app is checked at is measured. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const WIDTHS = [320, 390, 1024, 1440];

// The least room a loading piece keeps from its box's edge on any side, so it never sits on the
// border: a piece on the inner edge of a 1 px border reads 1 px, and 3 px leaves two pixels of the
// box's own fill between them. The tightest loaded content in a loading box is a count badge's
// numeral, which this check reads too (`loadedByWidth` in its report).
const FLOOR_PX = 3;

// How far under the loaded content's room a loading piece may sit, for rounding.
const ROUNDING_PX = 1;

// The setup wizard's step strip, the progress bar placed straight in its dialog beside the scroll
// area (`SetupGate.tsx:131-139`), runs edge to edge on purpose: it is the header's divider.
const SETUP_STEP_STRIP = '[role="dialog"]:has(> .setup-gate-scroll) > [role="progressbar"]';

/** Holds every API read `stub` has no answer for, so whatever waits on it keeps loading. */
const unanswered = (stub) => (url, request) => apiGet(url, request) && !(url.pathname in stub);

/** Clicks open, one by one, every closed card header in the page, measuring after each. */
const openEveryCard = async (page, measure) => {
  const closed = 'main div[role="button"][aria-expanded="false"]';
  const count = await page.locator(closed).count();
  for (let index = 0; index < count; index += 1) {
    const header = page.locator(closed).first();
    if ((await header.count()) === 0) break;
    const handle = await header.elementHandle();
    try {
      await handle.click();
      await waitFor(
        async () => (await handle.getAttribute('aria-expanded')) === 'true',
        `card ${index + 1} never opened`
      );
    } finally {
      await handle.dispose();
    }
    await page.waitForTimeout(400);
    await measure(`card ${index + 1}`);
  }
};

// Data has its own state below, which opens its import form and checks a connection.
const managementSections = sectionIds.filter((id) => id !== 'data');

/** Management > Storage with detected games and unmapped files whose cache-file count can run. */
const countingStub = () => ({
  ...makeStub(),
  '/api/games/detect/cached': {
    ...cachedDetection,
    unmapped_services: [
      { service: 'unknown-cdn', file_count: 40, total_bytes: 2 * 1024 ** 3, sample_urls: [] }
    ]
  }
});

/** Answers the count a Remove dialog starts, for the game or the unmapped files, as running at 40 percent. */
const countRunning = async (route, url, request) => {
  const starts = ['/api/cache/count/game/730', '/api/cache/count/unmapped'];
  if (request.method() === 'POST' && starts.includes(url.pathname)) {
    await route.fulfill({ json: { operationId: 'count-running', status: 'running' } });
    return true;
  }
  if (url.pathname === '/api/cache/count/count-running/status') {
    await route.fulfill({
      json: { operationId: 'count-running', isProcessing: true, percentComplete: 40 }
    });
    return true;
  }
  return false;
};

/** The first-run setup at `step`, signed in as the main admin. */
const setupStub = (step) => ({
  ...base(),
  '/api/system/setup': {
    ...answers()['/api/system/setup'],
    isCompleted: false,
    hasProcessedLogs: false,
    currentSetupStep: step
  }
});

// The steps a setup-status answer can open, not the product's whole flow: a step added to the
// product's flow is not measured until it is added here.
const setupSteps = [
  'permissions-check',
  'import-historical-data',
  'platform-setup',
  'steam-api-key',
  'steam-auth',
  'depot-init',
  'pics-progress',
  'epic-auth',
  'xbox-auth',
  'log-processing'
];

// The setup steps that open with no loading piece: nothing on them waits on an answer this test
// holds back.
const NO_PIECE_SETUP_STEPS = [
  'import-historical-data',
  'platform-setup',
  'steam-api-key',
  'steam-auth',
  'depot-init',
  'epic-auth',
  'xbox-auth',
  'log-processing'
];

const prefillStub = () => ({ ...prefillAnswers(), '/api/dashboard/batch': dashboardBatch() });

const PREFILL_PAGE = { ...LIVE, 'lancache-selected-service': 'steam' };

/** Management > Storage with the Corruption card open and one finished scan that flagged Steam. */
const corruptionStub = (runs) => ({
  ...makeBaseStub(runs),
  '/api/cache/corruption/cached': cachedCorruptionScan(2)
});
const CORRUPTION_OPEN = {
  ...LIVE,
  'management-active-section': 'storage',
  'management-corruption-expanded': 'true'
};

/** The Schedules section listing the scheduled prefill schedule, so its detail and menu draw. */
const scheduledPrefillStub = () => ({
  ...prefillSessionAnswers(),
  '/api/system/refresh-rate': { refreshRate: 'LIVE' },
  '/api/dashboard/batch': dashboardBatch(),
  '/api/system/schedules/notification-display-mode': { mode: 'full' },
  '/api/system/schedules': [
    {
      key: 'scheduledPrefill',
      intervalHours: 24,
      runOnStartup: false,
      isRunning: false,
      lastRunUtc: null,
      nextRunUtc: null,
      notificationMode: 'manual',
      notificationDisplayMode: 'card',
      notificationDisplayModeOverridden: false,
      supportsNotifications: true
    }
  ]
});

const EPIC_TITLE = 'management.sections.integrations.epicDaemonStatus.title';
const EPIC_SCHEDULE = {
  refreshIntervalHours: 24,
  isProcessing: false,
  lastRefreshTime: null,
  nextRefreshIn: 0,
  isAuthenticated: false
};

/** Integrations with Epic Games signed out and free to sign in. */
const epicSignInStub = () => ({
  ...base(),
  '/api/epic/game-mappings/auth-status': {
    isAuthenticated: false,
    canManage: true,
    canSignIn: true,
    canRecover: false,
    canLogout: false,
    canCancel: false,
    displayName: null,
    lastCollectionUtc: null,
    gamesDiscovered: 0
  },
  '/api/epic/game-mappings': [],
  '/api/epic/game-mappings/stats': { totalGames: 0 },
  '/api/epic/game-mappings/schedule': EPIC_SCHEDULE
});

/**
 * Answers the Epic sign-in's two posts in front of `serve`: the login gives a link, the code is
 * accepted, and from then on the schedule read names a running mapping, so the dialog keeps its
 * mapping progress bar.
 */
const epicMappingRoute = (serve) => {
  let accepted = false;
  return async (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    if (request.method() === 'POST' && pathname === '/api/epic/game-mappings/auth/login') {
      return route.fulfill({
        json: {
          authorizationUrl: 'https://example.invalid/epic',
          attemptId: 'epic-attempt',
          expiresAtUtc: '2099-01-01T00:00:00Z'
        }
      });
    }
    if (request.method() === 'POST' && pathname === '/api/epic/game-mappings/auth/complete') {
      accepted = true;
      return route.fulfill({ json: {} });
    }
    if (accepted && pathname === '/api/epic/game-mappings/schedule') {
      return route.fulfill({
        json: { ...EPIC_SCHEDULE, isProcessing: true, operationId: 'epic-mapping-run' }
      });
    }
    return serve(route);
  };
};

/** Clicks closed card headers open until `target` (a locator) shows, at most ten. */
const openUntil = async (page, target) => {
  const closed = page.locator('main div[role="button"][aria-expanded="false"]');
  for (let tries = 0; tries < 10 && !(await target.isVisible()); tries += 1) {
    if ((await closed.count()) === 0) break;
    const handle = await closed.first().elementHandle();
    try {
      await handle.click();
      await waitFor(
        async () => (await handle.getAttribute('aria-expanded')) === 'true',
        `card ${tries + 1} never opened`
      );
    } finally {
      await handle.dispose();
    }
    await page.waitForTimeout(400);
  }
};

/** The Dashboard with its batch held, so the Recent Downloads card shows its placeholder rows. */
const dashboardLoading = {
  name: 'Dashboard',
  tab: 'dashboard',
  stored: LIVE,
  stub: base(),
  hold: under('/api/dashboard/batch'),
  shown: '.recent-downloads-panel .recent-downloads-skeleton',
  loaded: loadedBatch(),
  rows: '.rdl-row'
};

/** The Clients page with its batch held, so its list shows placeholder rows. */
const clientsLoading = {
  name: 'Clients page',
  tab: 'clients',
  stored: LIVE,
  stub: base(),
  hold: under('/api/dashboard/batch'),
  shown: '.clients-skeleton-line',
  loaded: loadedBatch()
};

/**
 * Each loading state: how it is reached, which answers it waits on, what shows it, the region it
 * is measured in, and the answers that load it when its loaded content is the comparison.
 */
const states = [
  dashboardLoading,
  clientsLoading,
  ...['normal', 'card', 'compact', 'retro'].map((view) => ({
    name: `Downloads page, ${view} view`,
    tab: 'downloads',
    stored: { ...LIVE, lancache_downloads_view_mode: view },
    stub: base(),
    hold: under('/api/downloads'),
    shown: view === 'retro' ? '.retro-skeleton' : '.virtual-list-loading'
  })),
  {
    name: 'Events page',
    tab: 'events',
    stored: LIVE,
    stub: base(),
    hold: under('/api/events'),
    shown: 'main .skeleton-shimmer >> visible=true'
  },
  {
    name: 'Users page',
    tab: 'users',
    stored: LIVE,
    stub: base(),
    hold: under('/api/sessions'),
    shown: 'main .skeleton-shimmer >> visible=true',
    loaded: base()
  },
  ...managementSections.map((section) => ({
    name: `Management ${section}`,
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': section },
    stub: base(),
    hold: apiGet,
    from: 'tab',
    shown: 'main div[role="button"][aria-expanded], main .skeleton-shimmer, main .animate-spin',
    walk: openEveryCard
  })),
  {
    name: 'Remove dialog while its count runs',
    tab: 'management',
    stored: {
      ...LIVE,
      'management-active-section': 'storage',
      'management-game-cache-expanded': 'true'
    },
    stub: countingStub(),
    hold: () => false,
    extra: countRunning,
    shown: '.mgmt-row',
    act: async (page) => {
      await page.evaluate(settle);
      const status = nextRead(page, '/api/cache/count/count-running/status', 200);
      await removeCounterStrike(page);
      await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
      await status;
      await page.locator('[role="dialog"] [role="progressbar"]').waitFor({ state: 'visible' });
      await page.waitForTimeout(600);
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Notification card progress',
    tab: 'dashboard',
    stored: LIVE,
    stub: makeBaseStub([operationRunRow('load-gap-run', { percentComplete: 40 })]),
    hold: () => false,
    shown: '.notification-card [role="progressbar"]',
    scope: '.notification-card'
  },
  {
    name: 'Prefill page loading card',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: prefillStub(),
    hold: (url) => url.pathname.startsWith('/hubs/steam-daemon'),
    // The Dashboard stands there first, with a spinner of its own.
    shown: 'main .max-w-2xl .animate-spin'
  },
  {
    name: 'Prefill page loading card during image download',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: prefillStub(),
    hold: () => false,
    wrap: (route) =>
      steamHubRoute(route, {
        GetMySessions: [],
        GetStart: { step: 'DownloadingImage', downloadedBytes: 12_345_678, session: null }
      }),
    shown: 'main .max-w-2xl .animate-spin'
  },
  {
    name: 'Prefill game picker loading list',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: prefillStub(),
    hold: under(`/api/steam-daemon/sessions/${SESSION_ID}/games`),
    wrap: steamHubRoute,
    shown: '.prefill-log-card',
    act: async (page) => {
      await page.getByRole('button', { name: 'Select Apps' }).first().click();
      await page.locator('[role="dialog"] .skeleton-shimmer').first().waitFor({ state: 'visible' });
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Prefill progress card while a prefill runs',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: {
      ...prefillStub(),
      [`/api/steam-daemon/sessions/${SESSION_ID}/runs`]: [runningRun()]
    },
    hold: () => false,
    wrap: (route) => steamHubRoute(route, { GetMySessions: [runningSession()] }),
    shown: '.prefill-progress-card'
  },
  {
    name: 'Prefill settings before they are read',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: prefillStub(),
    hold: under('/api/system/prefill-defaults'),
    wrap: steamHubRoute,
    shown: '.cmd-center .skeleton-shimmer',
    scope: '.cmd-center'
  },
  {
    name: 'Grafana rates before they are read',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'integrations' },
    stub: base(),
    hold: under('/api/metrics/'),
    shown: 'main div[role="button"][aria-expanded]',
    act: async (page) => {
      await openUntil(page, page.getByText('Data Refresh Rate', { exact: true }));
      await page
        .locator('main .skeleton-shimmer')
        .locator('visible=true')
        .first()
        .waitFor({ state: 'visible' });
    }
  },
  {
    name: 'Disk Cache card while its check for rsync is out',
    tab: 'management',
    stored: {
      ...LIVE,
      'management-active-section': 'storage',
      'management-disk-cache-expanded': 'true'
    },
    stub: makeStub(),
    hold: under('/api/system/rsync/available'),
    shown: '.mgmt-segment-row .skeleton-shimmer',
    scope: '.mgmt-segment-row'
  },
  {
    name: 'Guest access settings before they are read',
    tab: 'users',
    stub: answers(),
    hold: (url, request) =>
      apiGet(url, request) &&
      /guest\/([a-z]+-)?prefill\/config$|\/default-guest-preferences$/.test(url.pathname),
    shown: '.split-view ul.list-rows--items > li',
    act: async (page) => {
      await page.getByRole('button', { name: 'Guest access' }).first().click();
      await page.locator('.users-svc .skeleton-shimmer').first().waitFor({ state: 'visible' });
    },
    scope: '.split-view-detail'
  },
  {
    name: 'Default notification style before it is read',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'schedules' },
    stub: schedulesAnswers('dark-default'),
    hold: under('/api/system/schedules/notification-display-mode'),
    shown: '.schedule-default-style-control .skeleton-shimmer',
    scope: '.schedule-default-style-control'
  },
  {
    name: 'Display Preferences before they are read',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'settings' },
    stub: answers(),
    hold: under('/api/user-preferences'),
    shown: 'main div[role="button"][aria-expanded]',
    act: async (page) => {
      await openUntil(page, page.getByText('Sharp Corners', { exact: true }));
      await page.locator('main .skeleton-shimmer').first().waitFor({ state: 'visible' });
    }
  },
  {
    name: 'The header clock before its setting is read',
    tab: 'dashboard',
    stored: LIVE,
    stub: base(),
    hold: under('/api/user-preferences'),
    shown: 'header .skeleton-shimmer',
    scope: 'header'
  },
  {
    name: 'Prefill Steam sign-in dialog while it waits for approval',
    tab: 'prefill',
    stored: PREFILL_PAGE,
    stub: prefillStub(),
    hold: () => false,
    // Steam asks for phone approval, so the attempt waits with its spinner until it expires.
    wrap: (route) =>
      signInRoute(
        'steam',
        {
          ...makeChallenge('device-confirmation'),
          operationId: 'op-1',
          sessionId: SESSION_ID,
          loginAttempt: 1
        },
        steamHubRoute(route, {
          GetMySessions: [{ ...session(), authState: 'NotAuthenticated', loginAttempt: 0 }]
        }),
        { cancels: 0 }
      ),
    shown: '.prefill-log-card',
    act: async (page) => {
      await loginButton(page, 'steam').click();
      const dialog = page.locator('[role="dialog"]');
      await submitSteamPhoneStep(page);
      await dialog.locator('.animate-spin').first().waitFor({ state: 'visible' });
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Epic sign-in dialog while its game mapping runs',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'integrations' },
    stub: epicSignInStub(),
    hold: () => false,
    wrap: epicMappingRoute,
    shown: 'main div[role="button"][aria-expanded]',
    act: async (page) => {
      await page.evaluate(settle);
      const toggle = sectionToggle(page, EPIC_TITLE);
      await toggle.scrollIntoViewIfNeeded();
      await toggle.click();
      await page.getByRole('button', { name: 'Login with Epic Games' }).click();
      const dialog = page.locator('[role="dialog"]');
      await dialog.getByPlaceholder('Paste your authorization code here').fill('placeholder-code');
      await dialog.getByRole('button', { name: 'Submit code' }).click();
      await dialog.locator('[role="progressbar"]').waitFor({ state: 'visible' });
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Scheduled prefill activity dialog',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'schedules' },
    stub: scheduledPrefillStub(),
    hold: under('/api/system/prefill/persistent/list'),
    shown: 'main .schedule-card-description',
    act: async (page) => {
      await page.getByRole('button', { name: 'Actions', exact: true }).first().click();
      await page.getByText('View activity', { exact: true }).click();
      await page.locator('[role="dialog"] .animate-spin').first().waitFor({ state: 'visible' });
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Management data while a connection is checked',
    tab: 'management',
    stored: { ...LIVE, 'management-active-section': 'data' },
    stub: base(),
    hold: under('/api/migration/validate-connection'),
    shown: 'main div[role="button"][aria-expanded]',
    act: async (page) => {
      const validate = page.getByRole('button', { name: 'Validate', exact: true });
      await openUntil(page, validate);
      await page.getByRole('button', { name: 'Use raw connection string' }).click();
      await page
        .locator('input[placeholder^="Host="]')
        .fill('Host=db.test;Port=5432;Database=lancache;Username=reader;Password=placeholder');
      await validate.click();
      await page.locator('main .animate-spin').first().waitFor({ state: 'visible' });
    }
  },
  {
    name: 'Unmapped files count dialog while its count runs',
    tab: 'management',
    stored: {
      ...LIVE,
      'management-active-section': 'storage',
      'management-game-cache-expanded': 'true'
    },
    stub: countingStub(),
    hold: () => false,
    extra: countRunning,
    shown: '.mgmt-row',
    act: async (page) => {
      const status = nextRead(page, '/api/cache/count/count-running/status', 200);
      await page.getByRole('button', { name: 'Remove unmapped files' }).click();
      await page.locator('[role="dialog"]').waitFor({ state: 'visible' });
      await status;
      await page.locator('[role="dialog"] [role="progressbar"]').waitFor({ state: 'visible' });
      await page.waitForTimeout(600);
    },
    scope: '[role="dialog"]'
  },
  {
    name: 'Corruption scan running',
    tab: 'management',
    stored: CORRUPTION_OPEN,
    stub: corruptionStub([
      operationRunRow('corruption-run', {
        operationType: 'corruptionDetection',
        name: 'Corruption Detection',
        message: 'signalr.corruptionDetect.scanning',
        percentComplete: 40
      })
    ]),
    hold: () => false,
    shown: 'main .animate-spin'
  },
  {
    name: 'Corruption details loading',
    tab: 'management',
    stored: CORRUPTION_OPEN,
    stub: corruptionStub([]),
    hold: under('/api/cache/services/steam/corruption'),
    shown: 'main button[aria-label^="Show flagged files for"]',
    act: async (page) => {
      await page.locator('main button[aria-label^="Show flagged files for"]').first().click();
      await page.locator('main .animate-spin').first().waitFor({ state: 'visible' });
    }
  },
  ...setupSteps.map((step) => ({
    name: `Setup step ${step}`,
    tab: 'dashboard',
    stored: LIVE,
    stub: setupStub(step),
    hold: unanswered(setupStub(step)),
    shown: '[role="dialog"]',
    stepStrip: true
  }))
];

/** The sides of `box` that sit closer than they may, as sentences. */
const tooClose = (state, width, box, loaded) =>
  ['top', 'right', 'bottom', 'left'].flatMap((side) => {
    const gap = box[side];
    if (gap === null) return [];
    const twins = [side === 'left' ? loaded?.content.left : null, loaded?.rows[side]].filter(
      (twin) => twin !== null && twin !== undefined
    );
    const twin = twins.length ? Math.max(...twins) : null;
    const least = twin === null ? FLOOR_PX : Math.max(FLOOR_PX, twin - ROUNDING_PX);
    return gap < least
      ? [
          `${state.name} at ${width} px: ${box.pieces} ${box.piece} in ${box.box} sit ${gap} px ` +
            `from its ${side} edge, needs ${least} px ` +
            `(${twin === null ? 'floor' : `the loaded content sits ${twin} px in`})`
        ]
      : [];
  });

test(
  'while something loads, no loading piece sits on its box border or closer to it than the loaded content does',
  { skip: !process.env.PLAYWRIGHT_PATH, timeout: 1200000 },
  async (t) => {
    const unreached = [];
    const measuredStates = [];
    await withBrowser(async (browser) => {
      for (const state of states) {
        await t.test(state.name, async () => {
          const opened = await reach(browser, state, WIDTHS.at(-1));
          if (!opened) {
            unreached.push(state.name);
            return;
          }
          const { context, page, held } = opened;
          try {
            const scope = state.scope ?? 'body';
            const readings = [];
            const measure = async (step) => {
              for (const width of WIDTHS) {
                await resize(page, width);
                const read = await page.evaluate(readLoading, {
                  scope,
                  pieces: PIECES,
                  mark: MARK,
                  skip: SETUP_STEP_STRIP
                });
                assert.equal(read.innerWidth, width, 'viewport width');
                // Only the setup wizard's own step strip is left out, and it is always there once.
                assert.equal(
                  read.skipped,
                  state.stepStrip ? 1 : 0,
                  `${state.name} at ${width} px: setup step strips left out of the check`
                );
                readings.push({ step, width, boxes: read.boxes });
              }
            };
            await page.evaluate(settle);
            await measure('first');
            if (state.walk) await state.walk(page, measure);
            const loadedByWidth = {};
            if (state.loaded) {
              await held.release(state.loaded);
              await waitFor(
                async () =>
                  (await page.locator(state.shown).count()) === 0 &&
                  (!state.rows || (await page.locator(state.rows).first().isVisible())),
                `${state.name}: the loading pieces never went or the loaded rows never showed`
              );
              await page.waitForTimeout(600);
              const ids = [
                ...new Set(readings.flatMap((reading) => reading.boxes.map((box) => box.id)))
              ];
              for (const width of WIDTHS) {
                await resize(page, width);
                loadedByWidth[width] = await page.evaluate(readLoaded, {
                  ids,
                  pieces: PIECES,
                  mark: MARK,
                  rows: state.rows ?? null
                });
              }
            }
            if (process.env.LOADING_GAPS_REPORT) {
              console.log(JSON.stringify({ state: state.name, readings, loadedByWidth }));
            }
            if (readings.every((reading) => reading.boxes.length === 0)) {
              unreached.push(`${state.name} (opened, no loading piece drawn)`);
              return;
            }
            if (state.rows) {
              assert.ok(
                readings.some((reading) =>
                  reading.boxes.some(
                    (box) => typeof loadedByWidth[reading.width]?.[box.id]?.rows.top === 'number'
                  )
                ),
                `${state.name}: no loading box has loaded ${state.rows} rows to compare with`
              );
            }
            measuredStates.push(state.name);
            const problems = readings.flatMap((reading) =>
              reading.boxes.flatMap((box) =>
                tooClose(state, reading.width, box, loadedByWidth[reading.width]?.[box.id])
              )
            );
            assert.deepEqual(
              [...new Set(problems)],
              [],
              `${state.name}: a loading piece sits too close to its box edge`
            );
          } finally {
            await context.close();
          }
        });
      }
    });
    if (process.env.LOADING_GAPS_REPORT) console.log(JSON.stringify({ unreached, measuredStates }));
    assert.deepEqual(
      unreached,
      NO_PIECE_SETUP_STEPS.map((step) => `Setup step ${step} (opened, no loading piece drawn)`),
      'a loading state this test lists was not measured'
    );
  }
);

// How far the placeholder rows' room above and below may differ from the loaded rows' room in the
// same well, for rounding. Both are read from the well's border edge: the placeholders by their
// drawn bars, the loaded rows by their own text, icons and controls (`readLoaded`'s `content`), so
// a bar stands where the line it replaces is drawn.
const EVEN_ROOM_PX = 2;

// The Clients list's own row rule starts at 768 px (`clients.css`), so the list is also measured at
// both ends of the tablet range below the desktop layout.
const CLIENTS_WIDTHS = [...WIDTHS, 768, 1023];

/** The live speed answer: three games downloading now, so the Active tab draws three rows. */
const liveSpeeds = () => {
  const now = Date.now();
  const at = (seconds) => new Date(now + seconds * 1000).toISOString();
  const times = {
    firstSeenUtc: at(-60),
    lastSeenUtc: at(0),
    activeUntilUtc: at(3600)
  };
  return snapshot({
    timestampUtc: at(0),
    gameSpeeds: [730, 570, 440].map((steamAppId) =>
      game({
        key: `steam|10.0.0.1|app:${steamAppId}`,
        steamAppId,
        depotId: steamAppId + 1,
        ...times,
        sources: [source({ depotIds: [steamAppId + 1], ...times, measuredUntilUtc: at(2) })]
      })
    ),
    clientSpeeds: [client({ activeUntilUtc: times.activeUntilUtc })]
  });
};

/** The Dashboard with its live speed read held, switched to the Recent Downloads card's Active tab. */
const activeLoading = {
  tab: 'dashboard',
  stored: LIVE,
  stub: base(),
  hold: under('/api/speeds/current'),
  shown: '.recent-downloads-panel',
  act: async (page) => {
    await page.locator('.recent-downloads-panel .rdl-view-switch [role="radio"]').nth(1).click();
    await page
      .locator('.recent-downloads-panel [aria-busy="true"] .skeleton-shimmer')
      .first()
      .waitFor({ state: 'visible' });
  },
  loaded: { ...base(), '/api/speeds/current': liveSpeeds() },
  rows: '.rdl-row'
};

// The Recent Downloads well's height in px, by width, while the Recent tab loads, and the card's and
// the well's heights while the Active tab loads ([card, well]). Measured with
// `getBoundingClientRect()` on the built app in the two states below. The Recent tab's card height is
// `LOADING_HEIGHTS`; from 1024 px it follows Service Analytics beside it. In the Active state the
// Dashboard's own read has failed, and the row of its range chip keeps its room.
const RECENT_WELL_HEIGHTS = { 320: 416, 390: 352, 1024: 545.5, 1440: 348.3 };
const ACTIVE_HELD_HEIGHTS = {
  320: [672, 465],
  390: [608, 401],
  1024: [875, 672],
  1440: [652, 457]
};

// Both tabs of the Recent Downloads card draw their placeholder rows in the same well, and the
// [card, well] heights each keeps while it loads.
const downloadsCardTabs = [
  {
    tab: 'Recent',
    state: dashboardLoading,
    placeholders: '.recent-downloads-skeleton',
    heights: (width) => [LOADING_HEIGHTS[width][1], RECENT_WELL_HEIGHTS[width]]
  },
  {
    tab: 'Active',
    state: activeLoading,
    placeholders: '.recent-downloads-panel [aria-busy="true"]',
    heights: (width) => ACTIVE_HELD_HEIGHTS[width]
  }
];

/**
 * The sides, top and bottom, on which the placeholders' room `room` differs from the loaded rows'
 * room `twin` by more than EVEN_ROOM_PX, as sentences that start with `where`.
 */
const unevenRoom = (where, room, twin) =>
  ['top', 'bottom'].flatMap((side) =>
    room[side] !== null && twin[side] !== null && Math.abs(room[side] - twin[side]) <= EVEN_ROOM_PX
      ? []
      : [
          `${where}: the ${side === 'top' ? 'first' : 'last'} placeholder row sits ` +
            `${room[side] ?? 'cut off'} px from the well's ${side} edge, the loaded rows ` +
            `${twin[side] ?? 'cut off'} px`
        ]
  );

/**
 * Runs in the page: the room between the Clients page well's border edge and its first and last
 * placeholder bars, `{ top, bottom }`. Null when no well is drawn. The loading and loaded wells are
 * different elements, so the loaded well is read by `readLoaded` once `markLoaded` marks it.
 */
const clientsWellRoom = () => {
  const well = globalThis.document.querySelector('.clients-well');
  if (!well) return null;
  const b = well.getBoundingClientRect();
  const drawn = (box) => box.width > 0 && box.height > 0;
  const edges = [...well.querySelectorAll('.skeleton-shimmer')]
    .map((bar) => bar.getBoundingClientRect())
    .filter(drawn);
  if (!edges.length) return { top: null, bottom: null };
  const tenths = (value) => Math.round(value * 10) / 10;
  return {
    top: tenths(Math.min(...edges.map((edge) => edge.top)) - b.top),
    bottom: tenths(b.bottom - Math.max(...edges.map((edge) => edge.bottom)))
  };
};

/** Runs in the page: the Recent Downloads card's and its well's drawn heights, [card, well]. */
const downloadsCardHeights = () => {
  const card = globalThis.document.querySelector('.recent-downloads-panel');
  return [card, card.querySelector('.rdl-well')].map(
    (element) => Math.round(element.getBoundingClientRect().height * 10) / 10
  );
};

test(
  'while a list loads, its placeholder rows keep the room above and below that its loaded rows keep in the well, and the downloads card keeps its held height',
  { skip: !process.env.PLAYWRIGHT_PATH, timeout: 300000 },
  async (t) => {
    await withBrowser(async (browser) => {
      for (const { tab, state, placeholders, heights } of downloadsCardTabs) {
        await t.test(`${tab} tab`, async () => {
          const opened = await reach(browser, state, WIDTHS.at(-1));
          assert.ok(opened, `the ${tab} tab's placeholder rows never showed`);
          const { context, page, held } = opened;
          try {
            await page.evaluate(settle);
            const loading = {};
            const problems = [];
            for (const width of WIDTHS) {
              await resize(page, width);
              const read = await page.evaluate(readLoading, {
                scope: placeholders,
                pieces: PIECES,
                mark: MARK,
                skip: SETUP_STEP_STRIP
              });
              assert.equal(read.innerWidth, width, 'viewport width');
              loading[width] = read.boxes;
              const drawn = await page.evaluate(downloadsCardHeights);
              ['card', 'well'].forEach((part, index) => {
                const before = heights(width)[index];
                if (Math.abs(drawn[index] - before) > SLACK_PX) {
                  problems.push(
                    `${tab} tab at ${width} px: the ${part} is ${drawn[index]} px tall while ` +
                      `loading, where it was held at ${before} px`
                  );
                }
              });
            }
            const ids = [
              ...new Set(Object.values(loading).flatMap((boxes) => boxes.map((box) => box.id)))
            ];
            assert.equal(
              ids.length,
              1,
              `${tab} tab placeholder rows drawn in one well, found boxes ${ids.join(', ')}`
            );
            await held.release(state.loaded);
            await page.locator(placeholders).waitFor({ state: 'detached' });
            await page.locator(state.rows).first().waitFor({ state: 'visible' });
            await page.waitForTimeout(600);
            for (const width of WIDTHS) {
              await resize(page, width);
              const loaded = (
                await page.evaluate(readLoaded, {
                  ids,
                  pieces: PIECES,
                  mark: MARK,
                  rows: null
                })
              )[ids[0]];
              assert.ok(loaded, `the well is still drawn once the rows load at ${width} px`);
              const room = {
                top: leastRoom(loading[width], 'top'),
                bottom: leastRoom(loading[width], 'bottom')
              };
              if (process.env.LOADING_GAPS_REPORT) {
                console.log(JSON.stringify({ tab, width, loading: room, loaded: loaded.content }));
              }
              problems.push(...unevenRoom(`${tab} tab at ${width} px`, room, loaded.content));
            }
            assert.deepEqual(
              problems,
              [],
              `Recent Downloads ${tab} tab while loading: the placeholder rows keep a different room above or below than the loaded rows, or the card or well leaves its held height`
            );
          } finally {
            await context.close();
          }
        });
      }
      await t.test('Clients list', async () => {
        const opened = await reach(browser, clientsLoading, WIDTHS.at(-1));
        assert.ok(opened, "the Clients list's placeholder rows never showed");
        const { context, page, held } = opened;
        try {
          await page.evaluate(settle);
          const loading = {};
          for (const width of CLIENTS_WIDTHS) {
            await resize(page, width);
            assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
            loading[width] = await page.evaluate(clientsWellRoom);
            assert.ok(loading[width], `the Clients well is drawn while loading at ${width} px`);
          }
          await held.release(clientsLoading.loaded);
          await page.locator('.clients-skeleton-line').first().waitFor({ state: 'detached' });
          await page.locator('.clients-well .clients-cell').first().waitFor({ state: 'visible' });
          await page.waitForTimeout(600);
          const problems = [];
          for (const width of CLIENTS_WIDTHS) {
            await resize(page, width);
            const ids = await page.evaluate(markLoaded, { selector: '.clients-well', mark: MARK });
            const loaded = (
              await page.evaluate(readLoaded, { ids, pieces: PIECES, mark: MARK, rows: null })
            )[ids[0]]?.content;
            assert.ok(loaded, `the Clients well is drawn once loaded at ${width} px`);
            if (process.env.LOADING_GAPS_REPORT) {
              console.log(
                JSON.stringify({ list: 'Clients', width, loading: loading[width], loaded })
              );
            }
            problems.push(...unevenRoom(`Clients list at ${width} px`, loading[width], loaded));
          }
          assert.deepEqual(
            problems,
            [],
            'Clients list while loading: the placeholder rows keep a different room above or below than the loaded rows'
          );
        } finally {
          await context.close();
        }
      });
    });
  }
);
