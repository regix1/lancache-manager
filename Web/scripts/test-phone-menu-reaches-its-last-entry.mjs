import assert from 'node:assert/strict';
import { answers, openTab, takesPress } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * The page menu of the built app on a phone held sideways. The navigation bar sticks to the top, so
 * its open menu ends inside the window and scrolls on its own: the last entry, Management, can be
 * pressed. Needs a build and `PLAYWRIGHT_PATH`.
 */

const WINDOW = { width: 568, height: 320 };
const t = translator('en');

browserTest('the last entry of the phone menu can be pressed on a low window', async (browser) => {
  const { context, page } = await openTab(browser, {
    width: WINDOW.width,
    language: 'en',
    route: server(answers()),
    tab: 'users',
    shown: '.split-view ul.list-rows--items > li'
  });
  try {
    await page.setViewportSize(WINDOW);
    const nav = page.locator('nav').filter({
      has: page.getByRole('button', { name: t('nav.mainNavigation'), exact: true })
    });
    const barTop = () => nav.evaluate((bar) => bar.getBoundingClientRect().top);
    // Scrolls the page until the bar sticks.
    await page.evaluate((top) => globalThis.scrollBy(0, top + 20), await barTop());
    await page.evaluate(settle);
    assert.equal(await barTop(), 0, 'the bar does not stick to the top of the window');

    await nav.getByRole('button', { name: t('nav.mainNavigation'), exact: true }).click();
    const last = nav.getByRole('button', { name: t('nav.management'), exact: true });
    await last.waitFor();
    // The entries slide in one after the other.
    await page.waitForTimeout(1000);
    // A turn of the wheel over the open menu.
    await page.mouse.move(WINDOW.width / 2, WINDOW.height / 2);
    await page.mouse.wheel(0, 200);
    await page.waitForTimeout(500);

    const { bottom } = await last.evaluate((entry) => entry.getBoundingClientRect().toJSON());
    assert.ok(
      await last.evaluate(takesPress),
      `"${t('nav.management')}" ends ${Math.round(bottom - WINDOW.height)} px below the window ` +
        'and cannot be scrolled into it'
    );
    await last.click();
    await nav
      .locator('[aria-current="page"]', { hasText: t('nav.management') })
      .first()
      .waitFor({ state: 'attached' });
  } finally {
    await context.close();
  }
});
