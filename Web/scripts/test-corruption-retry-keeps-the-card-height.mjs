import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { checkRetryKeepsHeight } from './retry-card.mjs';
import { translator, withBrowser } from './transpile-module.mjs';

/**
 * Retry on the corruption card's error box keeps the box and the card's height until the read
 * answers, so the cards below stay where they are. The first load still draws its placeholder.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

for (const width of [1440, 390]) {
  test(`Retry moves nothing on the Storage page, ${width} px`, runsIfPlaywright, () =>
    withBrowser((browser) =>
      checkRetryKeepsHeight(browser, {
        width,
        stored: {
          'management-active-section': 'storage',
          'management-corruption-expanded': 'true'
        },
        url: '/api/cache/corruption/cached',
        route: makeStub(),
        title: t('management.corruption.errors.loadCachedData'),
        placeholder: `text="${t('management.corruption.loadingCachedData')}"`,
        cardHeight: 400,
        menu: { card: 'management.corruption.title', item: 'common.load' },
        again: true,
        works: { json: { hasCachedResults: false } },
        loaded: t('management.corruption.emptyStates.noCachedData.title')
      })
    )
  );
}
