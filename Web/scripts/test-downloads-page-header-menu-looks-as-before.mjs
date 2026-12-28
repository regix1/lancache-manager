import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo, readToolbar, SEARCH_ROW } from './downloads-demo.mjs';
import {
  clickSettings,
  closeMenu,
  menuLook,
  POPUP,
  resize,
  showing,
  showTab
} from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The main Downloads page's toolbar, its ... menu and its Settings panel, in the built app (run
// `npm run build` first) filled by the app's own Demo Mode on the Card view, at 1440, 1024 and
// 390 px (using the full 390 px width without the desktop scrollbar strip): the
// toolbar shows the four view choices, the All/Hit/Miss choices and one More actions button, each
// in its place; the button opens one 224 px column of four rows (Export JSON, Export CSV, Refresh
// game banners, Settings), each 36 px tall with one icon before its text and no choice marks;
// Settings opens the panel, whose content starts under a 1 px line. Runs only with PLAYWRIGHT_PATH
// set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 1024, 390];
const PANEL = '#downloads-settings-panel';
const MARK = 'data-header-look';
const SAME_PX = 1;
// How long the menu and the panel take to finish opening before they are measured.
const OPEN_WAIT_MS = 500;

const VIEW_KEYS = ['compact', 'card', 'normal', 'retro'].map(
  (view) => `downloads.tab.view.${view}`
);
const HIT_MISS_KEYS = ['All', 'Hit', 'Miss'].map(
  (bucket) => `downloads.tab.filters.hitMiss${bucket}`
);
const MORE_KEY = 'common.moreActions';
// The menu's rows, top to bottom, as they read on the starting release.
const ROW_KEYS = [
  'downloads.tab.export.json',
  'downloads.tab.export.csv',
  'downloads.tab.tooltips.refreshImages',
  'downloads.tab.tooltips.settings'
];

// The right-hand controls' boxes from the toolbar's top left corner (updated for the 390 px full width):
// [x, y, width, height] in px, in the order the page draws them.
const box = (x, y, width, height) => ({ x, y, width, height });
const wideControls = (left, top) => [
  box(left, top, 38, 32),
  box(left + 38, top, 38, 32),
  box(left + 76, top, 38, 32),
  box(left + 114, top, 38, 32),
  box(left + 168, top, 40.9, 32),
  box(left + 209, top, 43, 32),
  box(left + 252, top, 51.8, 32),
  box(left + 315.8, top - 4, 40, 40)
];
const CONTROLS = {
  1440: { keys: [...VIEW_KEYS, ...HIT_MISS_KEYS, MORE_KEY], boxes: wideControls(843.2, 69) },
  1024: { keys: [...VIEW_KEYS, ...HIT_MISS_KEYS, MORE_KEY], boxes: wideControls(577.2, 117) },
  390: {
    keys: [MORE_KEY, ...VIEW_KEYS, ...HIT_MISS_KEYS],
    boxes: [
      box(273, 13, 44, 44),
      box(17, 177, 35, 36),
      box(52, 177, 35, 36),
      box(87, 177, 35, 36),
      box(122, 177, 35, 36),
      box(173, 177, 46.66, 36),
      box(219.66, 177, 46.66, 36),
      box(266.33, 177, 46.66, 36)
    ]
  }
};
// The toolbar card's height with the panel shut and open, in px.
const TOOLBAR_HEIGHT = { 1440: 118, 1024: 166, 390: 230 };
const OPEN_HEIGHT = { 1440: 356, 1024: 404, 390: 596.5 };
// The menu on the starting release, the same at every width.
const MENU = { width: 224, height: 146, padding: '0px', border: '1px solid', radius: '6px' };
const ROW = { height: 36, width: 222, leftInset: 1, textInset: 35, firstTop: 1 };
// The panel content's top line, and how far below the panel's top it is drawn, in px.
const PANEL_LINE = { width: '1px', style: 'solid', below: 12 };

/**
 * Runs in the page: the lines drawn across the top of a block inside the settings panel (a top
 * border only, at least half the panel wide), each with its width, style and distance below the
 * panel's top.
 */
const panelLines = (panel) => {
  const element = globalThis.document.querySelector(panel);
  const panelBox = element.getBoundingClientRect();
  return [element, ...element.querySelectorAll('*')]
    .filter((block) => {
      const style = globalThis.getComputedStyle(block);
      const blockBox = block.getBoundingClientRect();
      return (
        blockBox.width >= panelBox.width / 2 &&
        parseFloat(style.borderTopWidth) > 0 &&
        style.borderTopStyle !== 'none' &&
        parseFloat(style.borderBottomWidth) === 0
      );
    })
    .map((block) => {
      const style = globalThis.getComputedStyle(block);
      return {
        width: style.borderTopWidth,
        style: style.borderTopStyle,
        below: block.getBoundingClientRect().top - panelBox.top
      };
    });
};

/** The lines naming each way `found` differs from `expected` beyond a pixel, prefixed `where`. */
const offBy = (where, found, expected) =>
  Object.entries(expected)
    .filter(([key, value]) =>
      typeof value === 'number' ? !(Math.abs(found[key] - value) <= SAME_PX) : found[key] !== value
    )
    .map(([key, value]) => `${where}: ${key} is ${found[key]}, not ${value}`);

/** Opens the More actions menu (the control at `index`) and returns what `openMenu` read. */
const openMore = async (page, index) => {
  const opened = await clickSettings(page, page.locator(`[${MARK}="button-${index}"]`), MARK);
  await page.waitForTimeout(OPEN_WAIT_MS);
  await page.evaluate(settle);
  return opened;
};

test(
  'the Downloads page toolbar, its More actions menu and its Settings panel draw as on the starting release',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440, view: 'card' });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const where = `${width} px`;
          const toolbar = await readToolbar(page, MARK);
          const names = CONTROLS[width].keys.map((key) => t(key));
          if (toolbar.names.join(' | ') !== names.join(' | ')) {
            wrong.push(
              `${where}: the toolbar draws ${toolbar.names.length} controls (${toolbar.names.join(', ')}), not ${names.length} (${names.join(', ')})`
            );
          } else {
            toolbar.boxes.forEach((found, index) =>
              wrong.push(...offBy(`${where}, ${names[index]}`, found, CONTROLS[width].boxes[index]))
            );
          }
          if (Math.abs(toolbar.toolbarHeight - TOOLBAR_HEIGHT[width]) > SAME_PX) {
            wrong.push(
              `${where}: the toolbar is ${toolbar.toolbarHeight} px tall, not ${TOOLBAR_HEIGHT[width]}`
            );
          }
          const more = toolbar.names.indexOf(t(MORE_KEY));
          if (more < 0) {
            wrong.push(`${where}: the toolbar has no ${t(MORE_KEY)} button to open its menu`);
            continue;
          }
          const opened = await openMore(page, more);
          const look = await page.evaluate(menuLook, { popup: POPUP, mark: MARK });
          await closeMenu(page);
          const rows = ROW_KEYS.map((key) => t(key));
          const found = opened.items.map(({ name }) => name);
          if (found.join(' | ') !== rows.join(' | ')) {
            wrong.push(`${where}: the menu's rows are ${found.join(', ')}, not ${rows.join(', ')}`);
          }
          wrong.push(...offBy(`${where}, the menu`, look.box, MENU));
          look.items.forEach((item, index) => {
            const at = `${where}, the row ${item.name}`;
            const measured = look.box.items[index];
            wrong.push(
              ...offBy(
                at,
                {
                  height: item.height,
                  width: measured.width,
                  leftInset: item.leftInset,
                  textInset: measured.textInset,
                  top: measured.top,
                  leadingIcons: item.leadingIcons,
                  icons: item.iconColors.length,
                  pressed: item.pressed
                },
                {
                  height: ROW.height,
                  width: ROW.width,
                  leftInset: ROW.leftInset,
                  textInset: ROW.textInset,
                  top: ROW.firstTop + index * ROW.height,
                  leadingIcons: 1,
                  icons: 1,
                  pressed: null
                }
              )
            );
          });
          // Settings opens the panel.
          const reopened = await openMore(page, more);
          const settingsRow = reopened.items.findIndex(({ name }) => name === rows.at(-1));
          if (settingsRow < 0) {
            await closeMenu(page);
            continue;
          }
          await page.locator(`[${MARK}="item-${settingsRow}"]`).click();
          await page.locator(`${PANEL}.is-open`).waitFor({ state: 'visible' });
          await page.evaluate(settle);
          const withPanel = await readToolbar(page, MARK);
          if (Math.abs(withPanel.toolbarHeight - OPEN_HEIGHT[width]) > SAME_PX) {
            wrong.push(
              `${where}: with the panel open the toolbar is ${withPanel.toolbarHeight} px tall, not ${OPEN_HEIGHT[width]}`
            );
          }
          const lines = await page.evaluate(panelLines, PANEL);
          if (lines.length !== 1) {
            wrong.push(
              `${where}: the open panel draws ${lines.length} lines across its content, not one above Quick presets`
            );
          } else {
            wrong.push(...offBy(`${where}, the line above Quick presets`, lines[0], PANEL_LINE));
          }
          // Shut the panel the same way before the next width.
          const again = await openMore(page, withPanel.names.indexOf(t(MORE_KEY)));
          await page.locator(`[${MARK}="item-${settingsRow}"]`).click();
          await page.locator(`${PANEL}:not(.is-open)`).waitFor({ state: 'attached' });
          await page.evaluate(settle);
          assert.equal(again.menus, 1, `${where}: the menu did not open again to shut the panel`);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads page toolbar does not draw as it did:\n${wrong.join('\n')}`
      );
    })
);
