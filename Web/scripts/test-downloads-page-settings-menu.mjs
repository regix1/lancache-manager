import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo, readToolbar, SEARCH_ROW } from './downloads-demo.mjs';
import { clickSettings, closeMenu, resize, showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page keeps the view and Hit/Miss choices of its Recent toolbar on the toolbar and
// its actions in one More actions menu, in the built app (run `npm run build` first) filled by the
// app's own Demo Mode, at 1440 and 390 px: besides the search field and the filter dropdowns the
// toolbar draws four view choices, three Hit/Miss choices (one of each chosen) and one More actions
// button; that button opens one menu of actions only (no choice marks and no dropdown inside it);
// picking a toolbar choice marks it chosen and changes what the page shows; and the toolbar keeps
// its height and the list below it its place. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 390];
// The toolbar's choices: four views and three Hit/Miss filters, one of each chosen.
const CHOICES = 7;
const CHOSEN = 2;
// The toolbar card's height (settings panel shut) and the gap from it to the list below it (the
// 16 px of the page's block spacing), measured on the Demo Mode page before the change, in px.
const TOOLBAR_HEIGHT = { 1440: 118, 390: 230 };
const LIST_GAP = { 1440: 16, 390: 16 };
const SAME_PX = 1;
// Marks the toolbar's controls and the menu items for the clicks.
const MARK = 'data-settings-check';

/** Runs in the page: the main region's markup, to tell whether a pick changed what it shows. */
const mainMarkup = () => globalThis.document.querySelector('main')?.innerHTML ?? '';

/** Runs in the page: whether each toolbar control `toolbarControls` marked is a checked choice. */
const checkedMarks = (mark) =>
  [...globalThis.document.querySelectorAll(`[${mark}^="button-"]`)].map((element) =>
    element.getAttribute('aria-checked')
  );

test(
  'the Downloads toolbar keeps its view and Hit/Miss choices on the toolbar and its actions in one More actions menu',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const more = t('common.moreActions');
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'downloads', showing(page, SEARCH_ROW)),
          'the Downloads page never drew its toolbar'
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const where = `${width} px`;
          const read = () => readToolbar(page, MARK);
          const toolbar = await read();
          if (toolbar.toolbarHeight > TOOLBAR_HEIGHT[width] + SAME_PX) {
            wrong.push(
              `${where}: the toolbar is ${toolbar.toolbarHeight} px tall, not at most ${TOOLBAR_HEIGHT[width]}`
            );
          }
          if (toolbar.gap === null || Math.abs(toolbar.gap - LIST_GAP[width]) > SAME_PX) {
            wrong.push(
              `${where}: the list starts ${toolbar.gap} px below the toolbar, not ${LIST_GAP[width]}`
            );
          }
          const moreIndex = toolbar.names.indexOf(more);
          const checked = await page.evaluate(checkedMarks, MARK);
          const choices = checked.filter((value) => value !== null);
          if (
            moreIndex < 0 ||
            toolbar.names.length !== CHOICES + 1 ||
            choices.length !== CHOICES ||
            choices.filter((value) => value === 'true').length !== CHOSEN
          ) {
            wrong.push(
              `${where}: the toolbar draws ${toolbar.names.join(', ')} with ${choices.filter((value) => value === 'true').length} of ${choices.length} choices chosen, not ${CHOICES} choices (${CHOSEN} chosen) and one ${more} button`
            );
            continue;
          }
          const opened = await clickSettings(
            page,
            page.locator(`[${MARK}="button-${moreIndex}"]`),
            MARK
          );
          await closeMenu(page);
          if (opened.menus !== 1) {
            wrong.push(`${where}: the ${more} button opened ${opened.menus} menus, not one`);
          }
          for (const { name } of opened.items.filter(({ nested }) => nested)) {
            wrong.push(`${where}: the menu item ${name} opens a second popup`);
          }
          for (const { name } of opened.items.filter(({ pressed }) => pressed !== null)) {
            wrong.push(`${where}: the menu item ${name} is a choice, not an action`);
          }
          let changed = 0;
          const choiceIndexes = checked
            .map((value, index) => (value === null ? -1 : index))
            .filter((index) => index >= 0);
          for (const index of choiceIndexes) {
            const name = (await read()).names[index];
            const before = await page.evaluate(mainMarkup);
            await page.locator(`[${MARK}="button-${index}"]`).click();
            await page.evaluate(settle);
            if ((await page.evaluate(mainMarkup)) !== before) changed += 1;
            // A new view can redraw the toolbar, so its controls are found and marked again.
            const after = await read();
            const marks = await page.evaluate(checkedMarks, MARK);
            const picked = after.names.indexOf(name);
            if (
              marks[picked] !== 'true' ||
              marks.filter((value) => value === 'true').length !== CHOSEN
            ) {
              wrong.push(
                `${where}: after picking ${name} it is ${marks[picked] === 'true' ? '' : 'not '}marked chosen and ${marks.filter((value) => value === 'true').length} choices are`
              );
            }
          }
          if (changed === 0) {
            wrong.push(`${where}: no choice on the toolbar changed what the page shows`);
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads toolbar does not keep its choices on the toolbar and its actions in one menu:\n${wrong.join('\n')}`
      );
    })
);
