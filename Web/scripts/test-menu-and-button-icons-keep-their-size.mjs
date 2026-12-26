import assert from 'node:assert/strict';
import { runningEvent } from './live-refetch-harness.mjs';
import { LIVE, loadedBatch } from './loading-pieces-harness.mjs';
import { answers, onPhones } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// Two places of the built app (run `npm run build` first) that a 320 px phone has little room for,
// read at 320 and 390 px in English and Chinese: the event picker's menu on the Dashboard's Compare
// tab, and the guest button of the sign-in page while the server has no downloads yet. Runs only
// with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

// The least room, in px, between a button's side and its content.
const BUTTON_ROOM_PX = 12;
// The width the event picker asks for (`w-72`), which fits a 320 px window with its margins.
const MENU_WIDTH_PX = 288;

browserTest("the event picker's menu lies whole inside the window", (browser) =>
  onPhones(browser, {
    target: {
      stored: LIVE,
      route: server({ ...loadedBatch(), '/api/events': [runningEvent] }),
      tab: 'dashboard',
      shown: '.line-trend-controls'
    },
    read: async (page, translate) => {
      await page
        .getByRole('radio', { name: translate('widgets.eventCompare.title'), exact: true })
        .click();
      await page.locator('.line-trend-actions .msd-trigger').click();
      const menu = page.locator('.msd-dropdown');
      await menu.waitFor();
      await page.evaluate(settle);
      const { left, right, width, pageWidth } = await menu.evaluate((element) => {
        const box = element.getBoundingClientRect();
        return {
          left: box.left,
          right: box.right,
          width: globalThis.innerWidth,
          pageWidth: globalThis.document.documentElement.scrollWidth
        };
      });
      return [
        ...(left < 0 || right > width
          ? [`the menu spans ${Math.round(left)} to ${Math.round(right)} px`]
          : []),
        ...(Math.abs(right - left - MENU_WIDTH_PX) > 0.5
          ? [`the menu is ${Math.round(right - left)} px wide instead of ${MENU_WIDTH_PX}`]
          : []),
        ...(pageWidth > width ? ['the open menu lets the page be pushed sideways'] : [])
      ];
    }
  })
);

browserTest('the guest button without data keeps its icon and one line whole', (browser) => {
  const stub = answers();
  stub['/api/auth/status'] = {
    ...stub['/api/auth/status'],
    isAuthenticated: false,
    sessionType: null,
    sessionId: null,
    accountId: null,
    isMainAdmin: false,
    hasData: false,
    hasBeenInitialized: false,
    hasDataLoaded: false
  };
  return onPhones(browser, {
    target: { route: server(stub), tab: 'dashboard', shown: 'input[autocomplete="username"]' },
    read: async (page, translate) => {
      const label = translate('modals.auth.guestMode.noDataButton');
      const button = page.locator('button', { hasText: label });
      await button.waitFor();
      await page.evaluate(settle);
      const { icon, lines, room } = await button.evaluate((element) => {
        const content = globalThis.document.createRange();
        content.selectNodeContents(element.firstElementChild);
        const { left, right } = content.getBoundingClientRect();
        const box = element.getBoundingClientRect();
        const text = globalThis.document.createRange();
        text.selectNodeContents(element.firstElementChild.lastChild);
        const picture = element.querySelector('svg').getBoundingClientRect();
        return {
          icon: { width: picture.width, height: picture.height },
          lines: new Set([...text.getClientRects()].map((line) => Math.round(line.top))).size,
          room: Math.min(left - box.left, box.right - right)
        };
      });
      assert.ok(icon.height > 0, 'the button draws its icon');
      return [
        ...(icon.width < icon.height - 0.5
          ? [`the icon is ${icon.width.toFixed(1)} px wide instead of ${icon.height.toFixed(1)}`]
          : []),
        ...(lines > 1 ? [`"${label}" takes ${lines} lines`] : []),
        ...(room < BUTTON_ROOM_PX - 0.5
          ? [`"${label}" leaves ${room.toFixed(1)} px at the side of its button`]
          : [])
      ];
    }
  });
});
