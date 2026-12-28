import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons } from './service-icons.mjs';
import { closeMenu, headerControls, openMenu, openTooltip, POPUP, resize } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first), filled by the app's
// own Demo Mode, at 1440 and 390 px: every row's icon sits in one 20 px box so all names share one
// left edge; the "Show all" button meets the 44 px phone target; a row's hit tooltip fits inside
// the phone's viewport and the card as one wrapped sentence; and the list-view button and the
// Service and Client filters sit in one settings menu at the end of the Recent/Active tab row, so
// no control row sits under the tabs. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
const CARD = '.recent-downloads-panel';
const HEADER = `${CARD} .rdl-header`;
const ROWS = `${CARD} .rdl-row`;
// The box every row icon draws inside, the phone target floor, and how far a measure may stray.
const ICON_PX = 20;
const PHONE_TARGET_PX = 44;
const SAME_PX = 1;
const PHONE = 390;
// What draws the Recent/Active tab row, and a help button, which is not a settings control.
const TAB_ROW = '.segmented-control-button';
const NOT_SETTINGS = '.help-popover-trigger';
// Marks the settings button and the menu items for the clicks.
const MARK = 'data-settings-check';

/** Runs in the page: the left edge of each row's name. */
const nameLefts = (rows) =>
  [...globalThis.document.querySelectorAll(rows)]
    .map((row) => row.querySelector('.rdl-row-name')?.getBoundingClientRect())
    .filter((box) => box && box.width > 0)
    .map((box) => Math.round(box.left * 10) / 10);

/**
 * Runs in the page: the pointer target of every button of the card drawn below its list's scroll
 * box. The target is the drawn box grown by any absolutely placed `::before` overlay centered on it,
 * which takes the taps around a button drawn smaller than the phone floor.
 */
const buttonsUnderList = (card) => {
  const panel = globalThis.document.querySelector(card);
  const list = panel.querySelector('.csb');
  const listBottom = list.getBoundingClientRect().bottom;
  const overlay = (button) => {
    const style = globalThis.getComputedStyle(button, '::before');
    if (style.content === 'none' || style.position !== 'absolute') return { width: 0, height: 0 };
    return { width: parseFloat(style.width) || 0, height: parseFloat(style.height) || 0 };
  };
  return [...panel.querySelectorAll('button')]
    .filter((button) => !list.contains(button))
    .map((button) => ({ box: button.getBoundingClientRect(), over: overlay(button) }))
    .filter(({ box }) => box.height > 0 && box.top >= listBottom - 1)
    .map(({ box, over }) => ({
      width: Math.round(Math.max(box.width, over.width)),
      height: Math.round(Math.max(box.height, over.height))
    }));
};

test(
  'every Dashboard Downloads row icon sits in one 20 px box so all names share one left edge',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        try {
          const icons = await dashboardServiceIcons(page);
          assert.ok(icons.length > 0, `${width} px: the card drew no row icon`);
          for (const icon of icons) {
            if (icon.width > ICON_PX + 0.5 || icon.height > ICON_PX + 0.5) {
              wrong.push(`${width} px: a row icon draws ${icon.width} x ${icon.height} px`);
            }
          }
          const lefts = await page.evaluate(nameLefts, ROWS);
          assert.ok(lefts.length > 1, `${width} px: the card drew ${lefts.length} row names`);
          const spread = Math.max(...lefts) - Math.min(...lefts);
          if (spread > SAME_PX) {
            wrong.push(
              `${width} px: row names start at ${[...new Set(lefts)].join(', ')} px, ${spread.toFixed(1)} px apart`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], `the row names do not share one left edge:\n${wrong.join('\n')}`);
    })
);

test('the Dashboard Downloads "Show all" button is 44 px tall on a phone', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const { context, page } = await openDemo(browser, { width: PHONE });
    let buttons;
    try {
      await dashboardServiceIcons(page);
      buttons = await page.evaluate(buttonsUnderList, CARD);
    } finally {
      await context.close();
    }
    assert.ok(buttons.length > 0, 'the card drew no "Show all" button under its list');
    const small = buttons.filter(({ height }) => height < PHONE_TARGET_PX);
    assert.deepEqual(
      small,
      [],
      `a button under the list takes taps in less than the ${PHONE_TARGET_PX} px phone target`
    );
  })
);

test(
  "a Dashboard Downloads row's hit tooltip wraps inside the card and the viewport on a phone",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemo(browser, { width: PHONE });
      let shown;
      try {
        await dashboardServiceIcons(page);
        await page.locator(`${ROWS} .rdl-row-hit [data-tooltip]`).first().hover();
        await page
          .locator('.tooltip-edge, .tooltip-overlay')
          .locator('visible=true')
          .first()
          .waitFor();
        await page.evaluate(settle);
        shown = await page.evaluate(openTooltip, CARD);
      } finally {
        await context.close();
      }
      assert.ok(shown, 'hovering the first row hit bar showed no tooltip');
      const wrong = [];
      if (shown.left < 0 || shown.right > shown.viewport) {
        wrong.push(`it spans ${shown.left}..${shown.right} px in a ${shown.viewport} px viewport`);
      }
      if (shown.width > shown.cardWidth) {
        wrong.push(`it is ${shown.width} px wide, wider than the ${shown.cardWidth} px card`);
      }
      if (shown.overflows) wrong.push('its text runs past its box');
      // One sentence, not fragments set apart by middle dots.
      if (shown.text.includes('·')) wrong.push('it joins fragments with middle dots');
      assert.deepEqual(
        wrong,
        [],
        `the row tooltip "${shown.text}" (${shown.lines} lines) does not fit as a sentence:\n${wrong.join('\n')}`
      );
    })
);

test(
  'the Dashboard Downloads list view and filters sit in one settings menu at the end of the tab row',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        await dashboardServiceIcons(page);
        for (const width of WIDTHS) {
          await resize(page, width);
          const where = `${width} px`;
          const { settings, tabsFound, below } = await page.evaluate(headerControls, {
            card: HEADER,
            header: HEADER,
            tabRow: TAB_ROW,
            skip: NOT_SETTINGS,
            mark: MARK
          });
          assert.ok(tabsFound, `${where}: no Recent/Active tab row drawn`);
          if (below.length > 0) {
            wrong.push(`${where}: controls below the tab row: ${below.join(', ')}`);
          }
          if (settings.length !== 1) {
            wrong.push(
              `${where}: ${settings.length} header controls besides the tabs (${settings.join(', ')}), not one settings button`
            );
            continue;
          }
          const level = await page.evaluate(
            ({ header, tabRow, mark }) => {
              const middle = (element) => {
                const box = element.getBoundingClientRect();
                return box.top + box.height / 2;
              };
              const button = globalThis.document.querySelector(`${header} [${mark}="button-0"]`);
              const tab = globalThis.document.querySelector(`${header} ${tabRow}`);
              return Math.abs(middle(button) - middle(tab));
            },
            { header: HEADER, tabRow: TAB_ROW, mark: MARK }
          );
          if (level > SAME_PX) {
            wrong.push(`${where}: the settings button sits ${level.toFixed(1)} px off the tab row`);
          }
          await page.locator(`${HEADER} [${MARK}="button-0"]`).click();
          await page.evaluate(settle);
          const opened = await page.evaluate(openMenu, { popup: POPUP, mark: MARK });
          await closeMenu(page);
          if (opened.menus !== 1) {
            wrong.push(`${where}: the settings button opened ${opened.menus} menus, not one`);
            continue;
          }
          for (const { name } of opened.items.filter(({ nested }) => nested)) {
            wrong.push(`${where}: the menu item ${name} opens a second popup`);
          }
          // The list-view action, at least one Service choice and at least one Client choice.
          if (opened.items.length < 3) {
            wrong.push(
              `${where}: the menu holds ${opened.items.length} items (${opened.items.map(({ name }) => name).join(', ')})`
            );
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card controls are not in one settings menu:\n${wrong.join('\n')}`
      );
    })
);
