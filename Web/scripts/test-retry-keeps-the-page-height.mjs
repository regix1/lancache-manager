import test, { describe } from 'node:test';
import { checkRetryKeepsHeight, VIEWS } from './retry-card.mjs';
import { withBrowser } from './transpile-module.mjs';

/**
 * Retry on an error box whose first load failed keeps the box and the page's height until the read
 * answers, so what stands below stays where it is. The first load still draws its placeholder.
 * While the read is out, from Retry or from a menu, the Retry of every box of that read looks busy
 * and a second press sends nothing. Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

// Each case waits on its own page most of the time, so three run side by side.
describe('Retry moves nothing until it answers', { ...runsIfPlaywright, concurrency: 3 }, () => {
  for (const [name, view] of Object.entries(VIEWS)) {
    for (const width of [1440, 390]) {
      test(`${name}, ${width} px`, () =>
        withBrowser((browser) =>
          checkRetryKeepsHeight(browser, {
            ...view,
            width,
            boxes: view.boxes?.[width],
            cardHeight: view.cardHeight?.[width]
          })
        ));
    }
  }
});
