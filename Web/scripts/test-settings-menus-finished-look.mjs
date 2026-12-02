import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import {
  closeMenu,
  markTriggers,
  menuLook,
  openMenu,
  POPUP,
  resize,
  showCardTab,
  showing,
  showTab
} from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Service Analytics card's settings menu wears the finished "tinted row" look the user picked,
// in the built app (run `npm run build` first) filled by the app's own Demo Mode, at 1440 and 390
// px in a dark and a light theme. (The Downloads page toolbar keeps its More actions menu of
// actions as it was on the starting release, so it is not a settings menu here.) A settings menu
// is every menu opened from a menu button on that card that offers choices (items carrying
// `aria-pressed`). In each one: the chosen row is tinted apart from the panel and from an unchosen
// row, and carries one mark, a check in the theme's selected text color at the row's right end; an
// unchosen choice draws no icon; every row stands 4 px in from the panel edge and is at least 36 px
// tall on a desktop and 44 px on a phone; and in a dark theme the panel casts no shadow. A second
// test opens the card's own settings button once per width, the way a user reaches it. Runs only
// with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
const PHONE = 390;
const THEMES = [
  { key: 'dark-default', dark: true },
  { key: 'light-default', dark: false }
];
// The phone touch target floor, in px, with half a pixel of rounding slack.
const PHONE_ROW = 44;
const SLACK = 0.5;
// The desktop row floor, and the panel inset every row stands off its edge by, each within a pixel.
const DESKTOP_ROW = 36;
const INSET_PX = 4;
const SAME_PX = 1;
// The check sits at the row's right end, inside the row's side padding.
const CHECK_END_PX = 16;
// The menu buttons of each surface: every trigger `ActionMenu` wraps.
const TRIGGER = '[data-action-menu-trigger="true"] > *';
const CARD = '.service-chart-panel';
const SURFACES = [
  {
    name: 'Service Analytics',
    tab: 'dashboard',
    shown: CARD,
    scope: `${CARD} .service-analytics-header`,
    // Only the Games view offers choices in its menu.
    view: 'games'
  }
];
// Marks the menu buttons and the menu items for the clicks.
const MARK = 'data-settings-look';

const CLEAR = 'rgba(0, 0, 0, 0)';

/** The look rules one open settings menu breaks, each as a line naming where. */
const lookBreaks = (look, where, { width, dark }) => {
  const wrong = [];
  const choices = look.items.filter(({ pressed }) => pressed !== null);
  const chosen = choices.filter(({ pressed }) => pressed === 'true');
  const unchosen = choices.filter(({ pressed }) => pressed !== 'true');
  if (chosen.length === 0) wrong.push(`${where}: the menu marks no choice as chosen`);
  for (const row of chosen) {
    if (row.fill === CLEAR || row.fill === look.fill) {
      wrong.push(`${where}: the chosen row ${row.name} is not tinted (fill ${row.fill})`);
    }
    for (const other of unchosen.filter(({ fill }) => fill === row.fill)) {
      wrong.push(`${where}: the chosen row ${row.name} has the same fill as ${other.name}`);
    }
    if (row.iconColors.length !== 1) {
      wrong.push(
        `${where}: the chosen row ${row.name} draws ${row.iconColors.length} marks, not one check`
      );
    } else if (row.iconColors[0] !== look.selectedText) {
      wrong.push(
        `${where}: the chosen row ${row.name} draws its check in ${row.iconColors[0]}, not the selected text color ${look.selectedText}`
      );
    }
    if (row.iconColors.length === 1 && row.lastIconGap > CHECK_END_PX) {
      wrong.push(
        `${where}: the chosen row ${row.name} draws its check ${row.lastIconGap} px from its right end, not at the end`
      );
    }
  }
  for (const row of unchosen.filter(({ iconColors }) => iconColors.length !== 0)) {
    wrong.push(`${where}: the choice ${row.name} draws ${row.iconColors.length} icons, not none`);
  }
  if (width === PHONE) {
    for (const row of look.items.filter(({ height }) => height < PHONE_ROW - SLACK)) {
      wrong.push(`${where}: the row ${row.name} is ${row.height} px tall, under ${PHONE_ROW}`);
    }
  } else {
    for (const row of look.items.filter(({ height }) => height < DESKTOP_ROW - SAME_PX)) {
      wrong.push(`${where}: the row ${row.name} is ${row.height} px tall, under ${DESKTOP_ROW}`);
    }
  }
  for (const row of look.items.filter(({ leftInset }) => leftInset < INSET_PX - SAME_PX)) {
    wrong.push(
      `${where}: the row ${row.name} starts ${row.leftInset} px from the panel edge, not ${INSET_PX}`
    );
  }
  if (dark && look.shadow !== 'none') {
    wrong.push(`${where}: the menu casts a shadow in a dark theme (${look.shadow})`);
  }
  return wrong;
};

test(
  'the Service Analytics settings menu marks the chosen row with a tint and one check, keeps phone rows 44 px and casts no dark shadow',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let menusFound = 0;
      for (const theme of THEMES) {
        const { context, page } = await openDemo(browser, { width: 1440, theme: theme.key });
        try {
          for (const surface of SURFACES) {
            assert.ok(
              await showTab(page, surface.tab, showing(page, surface.shown)),
              `${surface.name} never drew`
            );
            await resize(page, 1440);
            if (surface.view) {
              await showCardTab(page, CARD, `dashboard.serviceAnalytics.tabs.${surface.view}`);
            }
            for (const width of WIDTHS) {
              await resize(page, width);
              const where = `${surface.name}, ${width} px, ${theme.key}`;
              const triggers = (
                await page.evaluate(markTriggers, {
                  scope: surface.scope,
                  around: surface.around,
                  trigger: TRIGGER,
                  mark: MARK
                })
              ).length;
              let settingsMenus = 0;
              for (let index = 0; index < triggers; index += 1) {
                await page.locator(`[${MARK}="trigger-${index}"]`).click();
                await page.evaluate(settle);
                const opened = await page.evaluate(openMenu, { popup: POPUP, mark: MARK });
                if (opened.menus === 1 && opened.items.some(({ pressed }) => pressed !== null)) {
                  settingsMenus += 1;
                  const look = await page.evaluate(menuLook, { popup: POPUP, mark: MARK });
                  wrong.push(...lookBreaks(look, where, { width, dark: theme.dark }));
                }
                await closeMenu(page);
              }
              if (settingsMenus === 0) {
                wrong.push(
                  `${where}: no settings menu with choices found (${triggers} menu buttons)`
                );
              }
              menusFound += settingsMenus;
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.ok(menusFound > 0, 'no settings menu was found on the card');
      assert.deepEqual(wrong, [], `the settings menus miss the picked look:\n${wrong.join('\n')}`);
    })
);

/** The look rules the open menu breaks, or the one line saying no settings menu opened. */
const openedMenuBreaks = async (page, where, width) => {
  const opened = await page.evaluate(openMenu, { popup: POPUP, mark: MARK });
  if (opened.menus === 0 || opened.items.length === 0) return [`${where}: no settings menu opened`];
  const look = await page.evaluate(menuLook, { popup: POPUP, mark: MARK });
  // `openDemo` opens in its default dark theme.
  return lookBreaks(look, where, { width, dark: true });
};

test(
  'the card settings menus mark the chosen choice with one check and keep inset, touch-size rows',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, CARD)),
          'the Dashboard never drew the Service Analytics card'
        );
        await showCardTab(page, CARD, 'dashboard.serviceAnalytics.tabs.games');
        for (const width of WIDTHS) {
          await resize(page, width);
          await page.locator(`${CARD} .service-analytics-actions button`).first().click();
          await page.evaluate(settle);
          wrong.push(...(await openedMenuBreaks(page, `Service Analytics, ${width} px`, width)));
          await closeMenu(page);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the settings menus do not mark their pick as a dropdown does:\n${wrong.join('\n')}`
      );
    })
);
