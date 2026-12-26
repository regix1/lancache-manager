import assert from 'node:assert/strict';
import { MIN_CONTRAST, strongestPixel } from './contrast.mjs';
import { eventRow, iso, themeAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// The Dashboard of the built app in the dark and the light theme while two events run: the frame's
// bar lists them on hover, and the title of that list reads at 4.5 to 1 or more. Needs a build and
// `PLAYWRIGHT_PATH`.

/** The band around the title that shows only the ground the title stands on. */
const RING_PX = 2;

browserTest('the title over the list of running events reads', async (browser) => {
  const events = ['Harbor LAN', 'Winter LAN'].map((name, index) =>
    eventRow(index + 1, name, iso(-3600), iso(3600))
  );
  const pale = [];
  for (const theme of ['dark-default', 'light-default']) {
    const { context, page } = await openTab(browser, {
      width: 1440,
      // Three screen pixels for each CSS pixel, so that a letter's stroke shows its full color.
      deviceScaleFactor: 3,
      language: 'en',
      stored: { lancache_selected_theme: theme },
      route: server(themeAnswers(theme, { '/api/events': events, '/api/events/active': events })),
      tab: 'dashboard',
      shown: '.event-frame-bar-trigger'
    });
    try {
      await page.locator('.event-frame-bar-trigger').hover();
      const title = page.locator('.event-frame-tooltip-title');
      await title.waitFor();
      await page.evaluate(settle);
      const shown = await page.evaluate(() => globalThis.document.documentElement.dataset.theme);
      assert.equal(shown, theme.split('-')[0]);
      const { ratio } = await strongestPixel(page, await title.boundingBox(), RING_PX);
      if (ratio < MIN_CONTRAST) pale.push(`${theme}: ${ratio} to 1`);
    } finally {
      await context.close();
    }
  }
  assert.deepEqual(pale, [], pale.join('\n'));
});
