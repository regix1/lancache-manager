import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import {
  clickSettings,
  closeMenu,
  menuLook,
  openMenu,
  POPUP,
  resize,
  showing,
  showTab
} from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page toolbar, in the built app (run `npm run build` first) filled by the app's own
// Demo Mode. Its More actions menu starts every row's text on one edge, each row after one icon,
// on the Normal and Retro views at 1440 px and on a phone; its last row, Settings, shows and hides
// the presets and filters panel and is an action, not an on/off choice. A hit/miss filter other
// than All stays shown on the toolbar as its chosen choice, draws no cache chip in the toolbar,
// and the controls card keeps its height. The search placeholder reads as it did on the release
// this work started from, in English and Chinese, at 1440 and 390 px. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const zh = translator('zh');
const SEARCH_ROW = '.downloads-search-row';
const TOOLBAR_CARD = `.themed-border-radius:has(${SEARCH_ROW})`;
const TRIGGER = `${TOOLBAR_CARD} [data-action-menu-trigger="true"] > *`;
const PANEL = '#downloads-settings-panel';
const MARK = 'data-menu-edge';
// The first drawn More actions button, and what `menuLook` reads of the open menu.
const SETTINGS_BUTTON = `${TRIGGER} >> visible=true >> nth=0`;
const LOOK = { popup: POPUP, mark: MARK };
const SAME_PX = 1;
const WIDTHS = [1440, 390];

/** Runs in the page: whether the presets and filters panel shows any of its content. */
const panelShown = (panel) => {
  const element = globalThis.document.querySelector(panel);
  if (!element) return false;
  const box = element.getBoundingClientRect();
  return box.height > 1 && globalThis.getComputedStyle(element).visibility !== 'hidden';
};

/** The edge rules one open menu breaks, each as a line naming where. */
const edgeBreaks = (items, where) => {
  const wrong = [];
  const lefts = items.map(({ textLeft }) => textLeft).filter((left) => left !== null);
  const first = Math.min(...lefts);
  for (const item of items) {
    if (item.leadingIcons !== 1) {
      wrong.push(
        `${where}: the row ${item.name} draws ${item.leadingIcons} icons before its text, not one`
      );
    }
    if (item.textLeft !== null && item.textLeft - first > SAME_PX) {
      wrong.push(
        `${where}: the row ${item.name} starts its text at x ${Math.round(item.textLeft)}, not ${Math.round(first)}`
      );
    }
  }
  return wrong;
};

test(
  'the Downloads More actions menu starts every row on one edge after one icon and its Settings row opens the panel as an action',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const opened = await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
          assert.equal(opened.menus, 1, `${width} px: the menu button opened no menu`);
          wrong.push(
            ...edgeBreaks((await page.evaluate(menuLook, LOOK)).items, `${width} px, Normal`)
          );
          await closeMenu(page);
        }
        // The Retro view, picked on the toolbar, adds its fit columns row on a wide screen.
        await resize(page, 1440);
        const retro = page
          .locator(TOOLBAR_CARD)
          .getByRole('radio', { name: t('downloads.tab.view.retro'), exact: true });
        if ((await retro.count()) === 1) {
          await retro.click();
          await page.evaluate(settle);
          await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
          wrong.push(...edgeBreaks((await page.evaluate(menuLook, LOOK)).items, '1440 px, Retro'));
          await closeMenu(page);
        } else {
          wrong.push('1440 px: the toolbar offers no Retro view choice');
        }
        let menu;

        // The row that opens the presets and filters panel: each row tried from the menu's end
        // until the panel shows.
        assert.equal(await page.evaluate(panelShown, PANEL), false, 'the panel starts open');
        let toggle = -1;
        menu = await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
        const before = (await page.evaluate(menuLook, LOOK)).items;
        for (let index = menu.items.length - 1; index >= 0 && toggle < 0; index -= 1) {
          if (index !== menu.items.length - 1)
            menu = await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
          await page.locator(`[${MARK}="item-${index}"]`).click();
          await page.evaluate(settle);
          if ((await page.evaluate(openMenu, { popup: POPUP, mark: MARK })).menus > 0) {
            await closeMenu(page);
          }
          if (await page.evaluate(panelShown, PANEL)) toggle = index;
        }
        assert.ok(toggle >= 0, 'no settings menu row shows the presets and filters panel');
        const closedRow = before[toggle];
        // The row reads "Settings", the word of a key that outlives the row's own key.
        if (toggle !== before.length - 1 || closedRow.name !== t('management.nav.settings')) {
          wrong.push(
            `the panel row is "${closedRow.name}" at row ${toggle + 1} of ${before.length}, not the last row, Settings`
          );
        }
        await clickSettings(page, page.locator(SETTINGS_BUTTON), MARK);
        const after = (await page.evaluate(menuLook, LOOK)).items;
        await closeMenu(page);
        const openRow = after[toggle];
        for (const [state, row] of [
          ['closed', closedRow],
          ['open', openRow]
        ]) {
          if (row.pressed !== null) {
            wrong.push(
              `with the panel ${state} the row ${row.name} is an on/off choice (aria-pressed ${row.pressed}), not an action`
            );
          }
          if (row.fill !== closedRow.fill) {
            wrong.push(`with the panel ${state} the row ${row.name} changes its fill`);
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(wrong, [], `the More actions menu reads unevenly:\n${wrong.join('\n')}`);
    })
);

// The controls card's height, as drawn on the starting release (Demo Mode, measured on its build).
const CARD_HEIGHT = { 1440: 118, 390: 230 };

/** Runs in the page: the height of the controls card around the search row. */
const cardHeight = (row) =>
  globalThis.document.querySelector(row).closest('.themed-border-radius').getBoundingClientRect()
    .height;

test(
  'a hit/miss filter other than All stays shown as the chosen toolbar choice, with no cache chip in the toolbar',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const all = t('downloads.tab.filters.hitMissAll');
      const hit = t('downloads.tab.filters.hitMissHit');
      const removeName = t('downloads.tab.sessionFilters.chips.removeCacheStatus');
      const { context, page } = await openDemo(browser, { width: 1440 });
      const choice = (name) => page.locator(TOOLBAR_CARD).getByRole('radio', { name, exact: true });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const where = `${width} px`;
          const plain = await page.evaluate(cardHeight, SEARCH_ROW);
          if (Math.abs(plain - CARD_HEIGHT[width]) > SAME_PX) {
            wrong.push(
              `${where}: with no cache filter the controls card is ${plain} px tall, not ${CARD_HEIGHT[width]}`
            );
          }
          if ((await choice(hit).count()) !== 1 || (await choice(all).count()) !== 1) {
            wrong.push(`${where}: the toolbar draws no ${all}/${hit} choices`);
            continue;
          }
          await choice(hit).click();
          await page.evaluate(settle);
          if ((await choice(hit).getAttribute('aria-checked')) !== 'true') {
            wrong.push(`${where}: after picking ${hit} the toolbar does not show it chosen`);
          }
          const chips = await page
            .locator(TOOLBAR_CARD)
            .getByRole('button', { name: removeName, exact: true })
            .locator('visible=true')
            .count();
          if (chips !== 0) {
            wrong.push(
              `${where}: with the filter on ${hit} the toolbar draws ${chips} cache chips`
            );
          }
          const after = await page.evaluate(cardHeight, SEARCH_ROW);
          if (Math.abs(after - CARD_HEIGHT[width]) > SAME_PX) {
            wrong.push(
              `${where}: with the filter on ${hit} the controls card is ${after} px tall, not ${CARD_HEIGHT[width]}`
            );
          }
          await choice(all).click();
          await page.evaluate(settle);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the cache filter does not stay on the toolbar:\n${wrong.join('\n')}`
      );
    })
);

// The search placeholder of the release this work started from, in each language; the user asked
// for it back, so a cut at 390 px is reported rather than fixed by a shorter text.
const STARTING_PLACEHOLDER = {
  en: 'Search games, clients, depots...',
  zh: '搜索游戏、客户端、仓库...'
};

test(
  'the Downloads search placeholder reads as on the starting release in English and Chinese',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const [language, text] of Object.entries(STARTING_PLACEHOLDER)) {
        const translate = language === 'en' ? t : zh;
        if (translate('downloads.tab.searchPlaceholder') !== text) {
          wrong.push(
            `${language}: downloads.tab.searchPlaceholder reads "${translate('downloads.tab.searchPlaceholder')}", not "${text}"`
          );
        }
      }
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const shown = await page
            .locator(`${SEARCH_ROW} input`)
            .first()
            .getAttribute('placeholder');
          if (shown !== STARTING_PLACEHOLDER.en) {
            wrong.push(
              `${width} px, en: the search field shows "${shown}", not "${STARTING_PLACEHOLDER.en}"`
            );
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the search placeholder does not read as it did:\n${wrong.join('\n')}`
      );
    })
);
