import assert from 'node:assert/strict';
import { openDemo } from './downloads-demo.mjs';
import { answers, pickFilter, showing, shownText, showTab } from './tab-page.mjs';
import { browserTest, server, translator } from './transpile-module.mjs';

// Demo Mode lists no accounts. The empty list tells an admin that the accounts they create show
// there; a plain account may create none, so it is not told that. Needs a build and
// `PLAYWRIGHT_PATH`.

const t = translator('en');
const LIST = '.split-view-list-scroll';

/** The words of the empty account list that the reader `account` sees with Demo Mode on. */
const emptyAccounts = async (browser, account) => {
  const stub = answers();
  stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...account };
  const { context, page } = await openDemo(browser, { width: 1440, route: server(stub) });
  try {
    assert.ok(await showTab(page, 'users', showing(page, LIST)), 'the Users page never showed');
    await pickFilter(page, t, 'activeSessions.accountFilter');
    return await page.locator(LIST).evaluate(shownText);
  } finally {
    await context.close();
  }
};

browserTest('in Demo Mode only an admin reads about accounts they create', async (browser) => {
  const hint = t('user.panes.list.empty.accountsHint');
  const readers = {
    'the main admin': {},
    'another admin': { isMainAdmin: false },
    'a plain account': { isMainAdmin: false, sessionType: 'user' }
  };
  const told = {};
  for (const [reader, account] of Object.entries(readers)) {
    const list = await emptyAccounts(browser, account);
    assert.ok(list.includes(t('user.accounts.empty.title')), `the list of ${reader}: ${list}`);
    told[reader] = list.includes(hint);
  }
  assert.deepEqual(
    told,
    { 'the main admin': true, 'another admin': true, 'a plain account': false },
    `who reads "${hint}"`
  );
});
