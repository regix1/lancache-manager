import assert from 'node:assert/strict';
import test from 'node:test';
import { openCreateTheme, themeAnswers } from './live-refetch-harness.mjs';
import { themeToml, versionOf } from './stored-theme-files.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The tabs of the two theme dialogs show their whole label on a phone.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const FILE = themeToml('mine', 'Mine');

const openEditTheme = async (page, t) => {
  const card = page.locator('.grid > *', { has: page.getByText('Mine', { exact: true }) }).first();
  await card.locator('button').last().click();
  await page.evaluate(settle);
  await page.getByText(t('management.themes.actions.editTheme'), { exact: true }).click();
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.waitFor({ state: 'visible' });
  await page.evaluate(settle);
  return dialog;
};

for (const [name, open] of [
  ['create', openCreateTheme],
  ['edit', openEditTheme]
]) {
  test(`the tabs of the ${name} theme dialog read whole at 390 px`, runsIfPlaywright, async () => {
    await withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const t = translator(language);
        const answers = server(
          themeAnswers('dark-default', {
            '/api/themes': [{ id: 'mine', name: 'Mine', format: 'toml' }]
          })
        );
        const { context, page } = await openTab(browser, {
          width: 390,
          language,
          stored: { 'management-active-section': 'preferences' },
          route: (route) =>
            new URL(route.request().url()).pathname === '/api/themes/mine'
              ? route.fulfill({
                  body: FILE,
                  contentType: 'application/toml',
                  headers: { 'X-Theme-Version': versionOf(FILE) }
                })
              : answers(route),
          tab: 'management',
          shown: `button[aria-label="${t('management.actions.menuLabel')}"]`
        });
        try {
          const dialog = await open(page, t);
          const tabs = await dialog.locator('.segmented-control-button').evaluateAll((buttons) =>
            buttons.map((button) => {
              const cut = [button, ...button.querySelectorAll('*')].filter(
                (element) =>
                  element.scrollWidth > element.clientWidth &&
                  globalThis.getComputedStyle(element).overflowX !== 'visible'
              );
              return {
                text: button.innerText.trim(),
                cut: cut.map(
                  (element) => `needs ${element.scrollWidth}, has ${element.clientWidth}`
                )
              };
            })
          );
          assert.deepEqual(
            tabs,
            [
              'modals.theme.form.themeInfo',
              'management.themes.customize.colorGroups',
              'modals.theme.form.customCss'
            ].map((key) => ({ text: t(key), cut: [] })),
            language
          );
        } finally {
          await context.close();
        }
      }
    });
  });
}
