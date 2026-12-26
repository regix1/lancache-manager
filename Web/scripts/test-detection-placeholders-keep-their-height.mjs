import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { answerGet, openTab } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * Management > Storage > Game Cache Detection without results, in the built app. The section stands
 * at the height of its loading rows when the first answer is empty, while the results are read
 * again behind the spinner a scan draws too, and when that brings nothing either, so nothing below
 * it moves. A finished full scan that found nothing also draws its Unmapped list, in the same room.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const EMPTY_ANSWERS = {
  'before any scan': { hasCachedResults: false },
  'after a full scan that found nothing': {
    hasCachedResults: true,
    lastDetectionTime: '2026-12-07T10:00:00Z',
    totalGamesDetected: 0,
    totalServicesDetected: 0,
    games: [],
    services: [],
    unmapped_services: []
  }
};
/** The section's height with its five loading rows, by window width. */
const HEIGHTS = { 1440: 558, 390: 618, 320: 618 };

for (const [name, answer] of Object.entries(EMPTY_ANSWERS))
  for (const width of [1440, 390, 320])
    browserTest(
      `an empty game detection keeps the height of its loading rows ${name}, at ${width} px`,
      async (browser) => {
        const t = translator('en');
        let read = deferred();
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          stored: {
            'management-active-section': 'storage',
            'management-game-cache-expanded': 'true'
          },
          tab: 'management',
          shown: '.management-nav-container',
          route: answerGet(
            '/api/games/detect/cached',
            async (route) => {
              await read.promise;
              return route.fulfill({ json: answer });
            },
            makeStub()
          )
        });
        try {
          const card = page.locator('.group.themed-border-radius', {
            has: page.getByText(t('management.gameDetection.title'), { exact: true })
          });
          const heights = {};
          const measure = async (state, shown) => {
            await shown.first().waitFor();
            await page.evaluate(settle);
            heights[state] = (await card.boundingBox()).height;
            assert.equal(
              await card
                .getByText(t('management.gameDetection.emptyState.nothingUnmapped'))
                .count(),
              answer.unmapped_services && state !== 'loading rows' ? 1 : 0,
              `${state}: the Unmapped list`
            );
          };
          const empty = card.getByText(t('management.gameDetection.emptyState.noGamesServices'));
          await measure('loading rows', card.locator('.skeleton-shimmer'));
          read.resolve();
          await measure('empty', empty);

          read = deferred();
          await card
            .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
            .click();
          await page
            .locator('.am-dropdown')
            .getByRole('button', { name: t('common.load'), exact: true })
            .click();
          await measure('read again', card.getByText(t('management.gameDetection.scanningNote')));
          read.resolve();
          await measure('empty again', empty);

          for (const [state, height] of Object.entries(heights))
            assert.ok(
              Math.abs(height - HEIGHTS[width]) <= SLACK_PX,
              `${state}: ${height} px instead of ${HEIGHTS[width]} px (${JSON.stringify(heights)})`
            );
        } finally {
          await context.close();
        }
      }
    );
