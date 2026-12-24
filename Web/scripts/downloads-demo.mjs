import assert from 'node:assert/strict';
import { answers, openTab, resize, showing, showTab, toolbarControls } from './tab-page.mjs';
import { server, settle } from './transpile-module.mjs';

// The app as a reader meets it, with its own Demo Mode data on (Management > Settings > Demo
// Mode, the way a user turns it on), for the browser tests that open its pages.

// A Normal or Compact view row: each carries the key of the download group it shows.
export const NORMAL_ROWS = 'main [data-download-group-id]';

// The Downloads page's search row.
export const SEARCH_ROW = '.downloads-search-row';
// The toolbar card holding the search row, its controls, and the settings panel they open.
const TOOLBAR = '.themed-border-radius';
// Controls that are not the right-hand group: the search field, the dropdowns, the panel's own
// controls and any filter chip.
const NOT_RIGHT_GROUP =
  '.search-input-wrapper *, .ed-trigger, #downloads-settings-panel *, .ip-chip, .ip-chip *';

/** Reads the Downloads toolbar's right-hand controls, marking each with `mark` and its index. */
export const readToolbar = (page, mark) =>
  page.evaluate(toolbarControls, {
    searchRow: SEARCH_ROW,
    toolbar: TOOLBAR,
    skip: NOT_RIGHT_GROUP,
    mark
  });

/** Turns Demo Mode on, on a page that shows Management > Settings. */
export const turnOnDemo = async (page) => {
  await page.getByText('Demo Mode').first().click();
  await page
    .getByRole('button', { name: /^Disabled$/ })
    .first()
    .click();
  await page.evaluate(settle);
};

/**
 * Opens the built app at `width` in `theme` with Demo Mode turned on from Management > Settings,
 * the Downloads page stored on the `view` layout, and returns the context and page. `route` answers
 * the requests in place of the default answers, and `stored` adds to localStorage.
 */
export const openDemo = async (
  browser,
  { width, theme = 'dark-default', view = 'normal', route, stored = {} }
) => {
  const answered = answers();
  answered['/api/user-preferences'] = {
    ...answered['/api/user-preferences'],
    selectedTheme: theme
  };
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored: {
      'management-active-section': 'settings',
      lancache_downloads_view_mode: view,
      ...stored
    },
    route: route ?? server(answered),
    tab: 'management',
    shown: 'text=Demo Mode'
  });
  await turnOnDemo(page);
  return { context, page };
};

// The Dashboard Downloads card and the gear that opens its settings menu.
export const CARD = '.recent-downloads-panel';
export const GEAR = `${CARD} button[aria-expanded]`;
// How long the menu's entrance takes before it is measured.
const OPEN_WAIT_MS = 400;

/** Opens the Dashboard in Demo Mode at `width` and opens the Downloads card's settings menu. */
export const openSettingsMenu = async (browser, width) => {
  const opened = await openDemo(browser, { width });
  assert.ok(
    await showTab(opened.page, 'dashboard', showing(opened.page, CARD)),
    `${width} px: the Dashboard never drew the Downloads card`
  );
  await resize(opened.page, width);
  await opened.page.locator(GEAR).first().click();
  await opened.page.waitForTimeout(OPEN_WAIT_MS);
  await opened.page.evaluate(settle);
  return opened;
};
