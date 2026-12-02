import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, menuScrollsAndChecks, openTab, POPUP } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// The header's time range menu in the built app (run `npm run build` first), opened on a window too
// short for the whole menu below its button, as a phone held sideways gives. The menu is cut to the
// room below the button, and the reader scrolls it as one list: no scroll box sits inside another.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const TIME_MENU_BUTTON = `button[aria-label="${t('common.timeFilter.title')}"]`;
// Windows held sideways, each shorter than the menu's own height below its button.
const WINDOWS = [
  { width: 844, height: 340 },
  { width: 844, height: 300 }
];
// How long the menu's entrance takes before it is measured.
const OPEN_WAIT_MS = 400;

test('the header time menu cut to a short window scrolls as one list', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const wrong = [];
    for (const { width, height } of WINDOWS) {
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        route: server(answers()),
        tab: 'dashboard',
        shown: TIME_MENU_BUTTON
      });
      try {
        await page.setViewportSize({ width, height });
        await page.evaluate(settle);
        await page.locator(TIME_MENU_BUTTON).locator('visible=true').first().click();
        await page.waitForTimeout(OPEN_WAIT_MS);
        await page.evaluate(settle);
        const menu = await page.evaluate(menuScrollsAndChecks, { popup: POPUP });
        assert.ok(menu, `${width}x${height}: the time range button opened no menu`);
        assert.ok(menu.items.length > 1, `${width}x${height}: the menu drew no choices`);
        assert.ok(
          menu.scrolls > 0,
          `${width}x${height}: the whole menu fits, so this window checks nothing`
        );
        if (menu.scrolls > 1) {
          wrong.push(
            `${width}x${height}: the menu has ${menu.scrolls} scrolling boxes, one inside another`
          );
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], `the cut time range menu scrolls twice:\n${wrong.join('\n')}`);
  })
);
