import assert from 'node:assert/strict';
import { checkContrast } from './contrast.mjs';
import { cachedDetection } from './count-dialog-harness.mjs';
import { SESSION_ADDRESSES, SESSION_GROUP, sessionGroupRoute } from './downloads-page.mjs';
import { buildBatch, themeAnswers } from './live-refetch-harness.mjs';
import { LIVE } from './loading-pieces-harness.mjs';
import { ACTIVITY_LOG_KEY, prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import { showing, showTab } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// Texts of the built app (run `npm run build` first) that a person has to read although they are
// less important: the lines of the Activity Log on the Prefill page, and a game or service that is no
// longer in the cache, in each view that lists it. Each is read off the screen, in the dark and the
// light theme, on a wide window and on a phone, and stands out from its background by 4.5 to 1 or
// more. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const t = translator('en');
/**
 * Two texts whose color in the light theme is too weak on every row, in the cache or not: what a
 * table row took from the cache, and the name of a data source on Logs & Cache.
 */
const WEAK_EVERYWHERE = '.retro-cache-label-hit, .themed-badge.text-themed-accent';

/** The answers of `themeAnswers` that also show what is no longer in the cache. */
const withRemovedGames = (theme) =>
  themeAnswers(theme, { '/api/state/get-evicted-data-mode': { mode: 'show' } });

browserTest('the lines of the Activity Log read', (browser) => {
  const entries = ['info', 'success', 'warning', 'error'].map((type, index) => ({
    id: `line-${index}`,
    timestamp: new Date(Date.UTC(2026, 11, 7, 10, index)).toISOString(),
    type,
    message: `Line ${index}`,
    details: `Container: prefill-${index}`
  }));
  return checkContrast(browser, {
    target: (theme) => ({
      stored: { 'lancache-selected-service': 'steam' },
      route: steamHubRoute(
        server({
          ...prefillAnswers(),
          '/api/user-preferences': themeAnswers(theme)['/api/user-preferences']
        })
      ),
      tab: 'prefill',
      // The log is kept for the browser tab, so it is there once the page is opened again.
      shown: 'body'
    }),
    open: async (page) => {
      await page.evaluate(
        ([key, saved]) => globalThis.sessionStorage.setItem(key, saved),
        [ACTIVITY_LOG_KEY, JSON.stringify(entries)]
      );
      await page.reload();
      const shown = await showTab(page, 'prefill', showing(page, 'text="Container: prefill-3"'));
      assert.ok(shown, 'the Prefill page shows the saved log');
    },
    // The element that holds one line's time, message and details and no other line.
    scope: (page) =>
      page.locator('main div').filter({ hasText: /^[\d:]+Line \dContainer: prefill-\d$/ }),
    texts: entries.flatMap(({ message, details }) => [message, details])
  });
});

const REMOVED = t('common.evicted');
const GAME = 'Counter-Strike 2';
const SESSION_SIZE = '1.86 GB';
/** What the group took from the cache, which the table's row says beside the game's name. */
const HIT_SIZE = '11.18 GB';

/** The row or card of the removed game on Downloads. */
const removedGroup = (page) => page.locator(`[data-download-group-id="${SESSION_GROUP}"]`);

/** The innermost element inside `scope` that holds the "Evicted" mark and `text`. */
const removedWith = (scope, page, text) =>
  scope
    .locator('div')
    .filter({ hasText: text, has: page.getByText(REMOVED, { exact: true }), visible: true })
    .last();

/** The Downloads page in the view `view`, holding one removed game; `stored` adds to its settings. */
const downloads = (view, scope, stored = {}) => ({
  target: (theme) => ({
    stored: { ...LIVE, lancache_downloads_view_mode: view, ...stored },
    route: sessionGroupRoute({ stub: withRemovedGames(theme), isEvicted: true }),
    tab: 'downloads',
    shown: `text="${GAME}"`
  }),
  scope,
  texts: [REMOVED, GAME]
});

/** The same page with the game and one of its addresses opened: the newest removed session there. */
const sessions = (view) => ({
  ...downloads(view, (page) => removedWith(removedGroup(page), page, SESSION_SIZE)),
  open: async (page) => {
    await removedGroup(page).locator('button[aria-expanded]').first().click();
    await page.evaluate(settle);
    const address = removedGroup(page)
      .locator('button[aria-expanded]')
      .filter({ hasText: SESSION_ADDRESSES[0], visible: true });
    await address.waitFor();
    if ((await address.getAttribute('aria-expanded')) === 'false') await address.click();
    await page.evaluate(settle);
  },
  texts: [REMOVED, SESSION_SIZE]
});

/** The Dashboard's Downloads card, whose first game is a removed one. */
const dashboard = (detailed, texts) => ({
  target: (theme) => {
    const batch = buildBatch();
    batch.recentDownloads.groups[0].isEvicted = true;
    return {
      stored: { ...LIVE, lancache_dashboard_recent_detailed: String(detailed) },
      route: server({ ...withRemovedGames(theme), '/api/dashboard/batch': batch }),
      tab: 'dashboard',
      shown: '.rdl-row'
    };
  },
  scope: (page) => page.locator('.rdl-row', { hasText: GAME }),
  texts
});

const removedFacts = {
  is_evicted: true,
  evicted_downloads_count: 4,
  evicted_bytes: 9 * 1024 ** 3,
  cache_files_found: 0
};
const removedDetection = {
  ...cachedDetection,
  games: [{ ...cachedDetection.games[0], ...removedFacts }],
  services: [{ ...cachedDetection.services[0], ...removedFacts }]
};

/** The list of evicted items in Management > Logs & Cache: one game and one service. */
const evictedItems = {
  target: (theme) => ({
    stored: {
      'management-active-section': 'storage',
      'management-evicted-data-expanded-v2': 'true'
    },
    route: server({
      ...withRemovedGames(theme),
      '/api/games/detect/cached': removedDetection
    }),
    tab: 'management',
    shown: `text="${GAME}"`
  }),
  scope: (page) => page.locator('.mgmt-row').filter({ hasText: /Counter-Strike 2|Wsus/ }),
  texts: [REMOVED, GAME, 'Wsus']
};

/** Each view that lists what is no longer in the cache. */
const VIEWS = {
  'the compact list of Downloads': downloads('compact', removedGroup),
  'the sessions of the compact list': sessions('compact'),
  'the wide cards of Downloads': downloads('normal', removedGroup),
  'the sessions of the wide cards': sessions('normal'),
  'the card grid of Downloads': downloads(
    'card',
    (page) => page.locator(`[aria-label="${GAME}"]`),
    { downloads_banner_only: 'false' }
  ),
  'the table of Downloads': downloads('retro', (page) =>
    removedWith(page.locator('main'), page, HIT_SIZE)
  ),
  'the detailed Downloads card of the Dashboard': dashboard(true, [REMOVED, GAME]),
  'the simple Downloads card of the Dashboard': dashboard(false, [GAME]),
  'the evicted items of Logs & Cache': evictedItems
};

for (const [view, check] of Object.entries(VIEWS))
  browserTest(`a game that is no longer in the cache reads in ${view}`, (browser) =>
    checkContrast(browser, { ...check, skip: WEAK_EVERYWHERE })
  );
