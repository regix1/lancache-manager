import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { BODY, CARD, HEADER, showView } from './service-analytics-page.mjs';
import {
  clickSettings,
  closeMenu,
  headerControls,
  openMenu,
  POPUP,
  resize,
  showing,
  showTab
} from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Service Analytics card keeps its view settings in one menu, in the built app (run `npm run
// build` first) filled by the app's own Demo Mode, at 1440 and 390 px: every view draws no control
// below its tab row and at most one settings button in its header, exactly one on every view with a
// breakdown list; the button opens one menu whose
// items are the actions themselves (no dropdown opens inside it); its expand/collapse item shows
// and hides the breakdown list as the old toggle did; and on the Games view the menu's service
// choices filter the chart. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 390];
const TAB_KEYS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
// The views whose body draws the breakdown list the expand/collapse action shows and hides (every
// view but Compare, which had no list toggle either), and the one view with a content filter.
const LIST_VIEWS = new Set(['service', 'bandwidth', 'misses', 'games']);
const FILTER_VIEW = 'games';
// What draws the tab row: the tab strip, or on a phone its dropdown.
const TAB_ROW = '.segmented-control-button, .service-analytics-view-select';
// A help button beside the title is not a settings control.
const NOT_SETTINGS = '.help-popover-trigger';
// The one control allowed below the tab row: on a phone the Games view opens with the picked
// service's chip, whose x clears the pick; it draws only while a service is picked.
const PICKED_SERVICE_CLEAR = `${BODY} .ip-chip button`;
// Marks the settings button and the menu items for the clicks.
const MARK = 'data-settings-check';
// The card's one settings button, as `headerControls` marked it.
const SETTINGS_BUTTON = `${HEADER} [${MARK}="button-0"]`;

/** Runs in the page: whether the breakdown list shows, and the body's text, the chart's labels. */
const bodyState = (body) => {
  const region = [...globalThis.document.querySelectorAll(body)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  return {
    showList: region?.getAttribute('data-show-list') ?? null,
    text: region?.textContent ?? ''
  };
};

test(
  'every Service Analytics view keeps its settings in one header menu that toggles the list and filters Games',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, CARD)),
          'the Dashboard never drew'
        );
        for (const key of TAB_KEYS) {
          const label = t(`dashboard.serviceAnalytics.tabs.${key}`);
          await showView(page, key);
          for (const width of WIDTHS) {
            await resize(page, width);
            const where = `${width} px, ${label}`;
            const { settings, tabsFound, below } = await page.evaluate(headerControls, {
              card: CARD,
              header: HEADER,
              tabRow: TAB_ROW,
              skip: `${NOT_SETTINGS}, ${PICKED_SERVICE_CLEAR}`,
              mark: MARK
            });
            assert.ok(tabsFound, `${where}: no tab row drawn`);
            if (below.length > 0) {
              wrong.push(`${where}: controls below the tab row: ${below.join(', ')}`);
            }
            if (settings.length === 0 && !LIST_VIEWS.has(key)) continue;
            if (settings.length !== 1) {
              wrong.push(
                `${where}: ${settings.length} header controls besides the tabs (${settings.join(', ')}), not one settings button`
              );
              continue;
            }
            const before = await page.evaluate(bodyState, BODY);
            const opened = await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
            if (opened.menus !== 1) {
              wrong.push(`${where}: the settings button opened ${opened.menus} menus, not one`);
              await closeMenu(page);
              const after = await page.evaluate(bodyState, BODY);
              if (after.showList !== before.showList) {
                await page.locator(`${HEADER} [${MARK}="button-0"]`).click();
                await page.evaluate(settle);
              }
              continue;
            }
            for (const { name } of opened.items.filter(({ nested }) => nested)) {
              wrong.push(`${where}: the menu item ${name} opens a second popup`);
            }
            await closeMenu(page);
            if (!LIST_VIEWS.has(key)) continue;
            let toggles = 0;
            let filters = 0;
            for (let index = 0; index < opened.items.length; index += 1) {
              const start = await page.evaluate(bodyState, BODY);
              const menu = await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
              if (menu.menus !== 1) break;
              await page.locator(`[${MARK}="item-${index}"]`).click();
              await page.evaluate(settle);
              if ((await page.evaluate(openMenu, { popup: POPUP, mark: MARK })).menus > 0) {
                await closeMenu(page);
              }
              const end = await page.evaluate(bodyState, BODY);
              if (end.showList !== start.showList) {
                toggles += 1;
                await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
                await page.locator(`[${MARK}="item-${index}"]`).click();
                await page.evaluate(settle);
                if ((await page.evaluate(openMenu, { popup: POPUP, mark: MARK })).menus > 0) {
                  await closeMenu(page);
                }
                const back = await page.evaluate(bodyState, BODY);
                if (back.showList !== start.showList) {
                  wrong.push(`${where}: the expand/collapse item does not switch the list back`);
                }
              } else if (end.text !== start.text) {
                filters += 1;
              }
            }
            if (toggles !== 1) {
              wrong.push(
                `${where}: ${toggles} menu items show or hide the breakdown list, not one (items: ${opened.items.map(({ name }) => name).join(', ')})`
              );
            }
            if (key === FILTER_VIEW && filters === 0) {
              wrong.push(
                `${where}: no menu item filters the Games chart (items: ${opened.items.map(({ name }) => name).join(', ')})`
              );
            }
            if (key !== FILTER_VIEW && opened.items.length !== 1) {
              wrong.push(
                `${where}: the menu holds ${opened.items.length} items, not the expand/collapse item alone`
              );
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Service Analytics settings are not in one header menu:\n${wrong.join('\n')}`
      );
    })
);
