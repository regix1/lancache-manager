import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { SLACK_PX } from './live-refetch-harness.mjs';
import {
  drawnAs,
  evictionSettings,
  guestSettings,
  measureFirstRead,
  signInCard,
  storageCard,
  titled,
  VIEWS,
  widget
} from './retry-card.mjs';
import { browserTest, translator } from './transpile-module.mjs';

/**
 * Every card in the built app whose first read can fail: it keeps the height it had while loading,
 * so nothing below it jumps. One row per place, at 1440 and 390 px or at its own `widths`. The
 * datasource list is not here: its rows stay under the error, so it grows. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const SESSIONS = 'management.prefillSessions';

const topClients = (page) =>
  page.locator('.themed-card, .glass-card', { has: page.locator('.top-clients-controls') }).last();

/** A view of `retry-card.mjs` with the cards to measure on it, by the place each one stands for. */
const seen = (view, cards) => ({ ...VIEWS[view], cards });

const PAGES = [
  seen('six failed Dashboard cards', {
    RecentDownloadsPanel: drawnAs('.recent-downloads-panel'),
    BandwidthTrend: drawnAs('.line-trend-card'),
    'PeakUsageHours, its section failed': widget('widgets.peakUsageHours.title'),
    ServiceAnalyticsChart: drawnAs('.service-chart-panel'),
    TopClientsTable: topClients,
    CacheGrowthTrend: widget('widgets.cacheGrowthTrend.title')
  }),
  seen('the Dashboard whose whole batch failed', {
    'PeakUsageHours, the whole read failed': widget('widgets.peakUsageHours.title')
  }),
  seen('Event Compare', { EventCompareChart: drawnAs('.line-trend-card') }),
  storageCard(
    '/api/cache/corruption/cached',
    'management.corruption.errors.loadCachedData',
    { 'management-corruption-expanded': 'true' },
    { CorruptionManager: titled('management.corruption.title') }
  ),
  {
    ...storageCard(
      '/api/cache/corruption/history',
      'management.corruption.history.loadError',
      { 'management-corruption-expanded': 'true' },
      { CorruptionScanHistory: titled('management.corruption.history.title') },
      { ...makeStub(), '/api/cache/corruption/cached': { hasCachedResults: false } }
    ),
    prepare: async (page) =>
      page.getByText(t('management.corruption.history.title'), { exact: true }).first().click()
  },
  seen('Log Removal', { LogRemovalManager: titled('management.logRemoval.title') }),
  evictionSettings,
  storageCard(
    '/api/games/detect/cached',
    'management.storage.errors.fetchEvictedItems',
    { 'management-evicted-data-expanded-v2': 'true' },
    { 'StorageSection, evicted items': titled('management.sections.data.evictedItemsHeading') }
  ),
  {
    ...storageCard(
      '/api/games/detect/cached',
      'management.gameDetection.errors.syncFailed',
      { 'management-game-cache-expanded': 'true' },
      { GameCacheDetector: titled('management.gameDetection.title') }
    ),
    widths: [1440, 390, 320]
  },
  signInCard('epic'),
  signInCard('xbox'),
  seen('Live Sessions', {
    'PrefillSessionsSection, Live Sessions': titled(`${SESSIONS}.liveSessions`)
  }),
  seen('Session History', {
    'PrefillSessionsSection, Session History': titled(`${SESSIONS}.sessionHistory`)
  }),
  seen('Persistent Sessions', {
    'PrefillSessionsSection, Persistent Sessions': titled(`${SESSIONS}.persistentSessions.title`)
  }),
  seen('Banned Users', {
    'PrefillSessionsSection, Banned Users': titled(`${SESSIONS}.bannedUsers.title`)
  }),
  guestSettings
];

for (const width of [1440, 390, 320])
  browserTest(
    `a card whose first read failed keeps its height, at ${width} px`,
    async (browser) => {
      const wrong = [];
      for (const { widths = [1440, 390], ...view } of PAGES) {
        if (!widths.includes(width)) continue;
        const { loading, after } = await measureFirstRead(browser, view, width);
        for (const [name, height] of Object.entries(after))
          if (Math.abs(height - loading[name]) > SLACK_PX)
            wrong.push(
              `${name}, ${width} px: ${loading[name]} px while loading, ${height} px failed`
            );
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    }
  );
