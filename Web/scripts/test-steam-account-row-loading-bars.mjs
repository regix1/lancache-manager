import assert from 'node:assert/strict';
import { FREE, openIntegrations, PLATFORMS, SAVED } from './integration-sign-in-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * While Steam's first status read is out, the Steam account row draws two skeleton bars in the
 * held room instead of leaving the text blank, and keeps the same row height when the status
 * lands. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const WIDTHS = [390, 1440];
const HEIGHT_SLACK_PX = 1;

for (const [label, answer, expectedTitle] of [
  ['anonymous', FREE, t('management.steamAuth.status.anonymous')],
  ['signed in', SAVED, SAVED.username]
]) {
  browserTest(`Steam account row shows two bars while loading (${label})`, async (browser) => {
    for (const width of WIDTHS) {
      const read = deferred();
      const { context, page } = await openIntegrations(browser, width, {
        [`GET ${PLATFORMS.Steam.status}`]: async (route) => {
          const body = await read.promise;
          return route.fulfill({ json: body });
        }
      });
      try {
        const row = page.locator('.steam-integration .mgmt-list .mgmt-row').first();
        await row.waitFor({ state: 'visible' });
        await page.evaluate(settle);

        const bars = row.locator('.text-skeleton.skeleton-shimmer:visible');
        assert.equal(
          await bars.count(),
          2,
          `${label}, ${width} px: expected two visible loading bars in the Steam account row`
        );
        const hiddenText = await row.evaluate((el) =>
          [...el.querySelectorAll('.mgmt-row__title, .mgmt-row__meta')]
            .filter((child) => globalThis.getComputedStyle(child).visibility !== 'hidden')
            .map((child) => child.textContent?.trim() ?? '')
            .join('')
        );
        assert.equal(hiddenText, '', `${label}, ${width} px: account text showed while loading`);
        const loadingHeight = (await row.boundingBox()).height;

        read.resolve(answer);
        await waitFor(
          async () => (await bars.count()) === 0,
          `${label}, ${width} px: loading bars stayed after the read answered`
        );
        await row.getByText(expectedTitle, { exact: true }).locator('visible=true').waitFor();
        await page.evaluate(settle);
        const loadedHeight = (await row.boundingBox()).height;

        assert.ok(
          Math.abs(loadedHeight - loadingHeight) <= HEIGHT_SLACK_PX,
          `${label}, ${width} px: row height changed from ${loadingHeight} to ${loadedHeight}`
        );
      } finally {
        await context.close();
      }
    }
  });
}
