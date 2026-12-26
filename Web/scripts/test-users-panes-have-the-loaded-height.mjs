import assert from 'node:assert/strict';
import { PIECES } from './loading-pieces-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { checkLoadingHeights, drawnAs, guestSettings } from './retry-card.mjs';
import { adminName, answerGet, openTab, pickRow, shownText } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * The panes of the built app's Users page that wait for a read before they show: a guest, an
 * account's session and Guest access. A waiting pane is as high as the loaded one, so nothing on the
 * page jumps when the read answers. Until then the person sees the placeholder alone, and the
 * keyboard reaches nothing they cannot see. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const WIDTHS = [1440, 390, 320];
const DETAIL = '.split-view-detail';
const GUEST_DEFAULTS = '/api/auth/guest/config/duration';

/** The pane the list row `title` opens, held on the read of `url`; its first section is `section`. */
const pane = (title, url, section) => ({
  ...guestSettings,
  url,
  answer: { json: guestSettings.route[url] },
  prepare: (page) => pickRow(page, t, title),
  section: t(section),
  arrived: (page) => page.locator(DETAIL).getByText(t(section), { exact: true }),
  early: 0,
  // The whole pane, which on a wide window scrolls inside a column of a fixed height.
  cards: { pane: drawnAs(`${DETAIL}-scroll > .csb-viewport > *`) }
});

const GUEST = t('activeSessions.filters.guest');
const DEVICE = 'user.panes.sections.device';
const OWN_DEVICE = 'user.panes.sections.thisDevice';
const PANES = {
  'a guest, whose preferences are read': pane(GUEST, guestSettings.url, DEVICE),
  'a guest, while the guest defaults are read': pane(GUEST, GUEST_DEFAULTS, DEVICE),
  // The app has read this window's own preferences before the page opens, so only this read is left.
  "an account's session": pane(adminName, GUEST_DEFAULTS, OWN_DEVICE),
  "an account's session, while the accounts are read": pane(adminName, '/api/accounts', OWN_DEVICE),
  'Guest access': pane(
    t('activeSessions.access.title'),
    GUEST_DEFAULTS,
    'user.panes.sections.guestSignIn'
  )
};

/**
 * Runs in the page: gives the focus to everything in `column` that takes it, then takes it away
 * again. Returns how many things took it, and the names of those that nobody can see.
 */
const giveFocus = (column) => {
  const document = globalThis.document;
  const taken = [...column.querySelectorAll('*')].filter((element) => {
    element.focus({ preventScroll: true });
    return document.activeElement === element;
  });
  document.activeElement.blur();
  const unseen = taken.filter(
    (element) => !element.checkVisibility({ opacityProperty: true, visibilityProperty: true })
  );
  return {
    count: taken.length,
    unseen: unseen.map(
      (element) => element.getAttribute('aria-label') ?? element.textContent.trim()
    )
  };
};

checkLoadingHeights(PANES, WIDTHS);

for (const [name, { section, ...view }] of Object.entries(PANES)) {
  browserTest(`${name}: one picture of the pane shows at a time`, async (browser) => {
    const wrong = [];
    for (const width of WIDTHS) {
      const read = deferred();
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        tab: view.tab,
        shown: view.shown,
        route: answerGet(
          view.url,
          async (route) => {
            await read.promise;
            return route.fulfill(view.answer);
          },
          view.route
        )
      });
      try {
        await view.prepare(page);
        const column = page.locator(DETAIL);
        const placeholder = column.locator(PIECES).locator('visible=true');
        const words = async () => (await column.evaluate(shownText)).toLowerCase();
        await placeholder.first().waitFor();
        await page.evaluate(settle);
        if ((await words()).includes(section.toLowerCase()))
          wrong.push(`${width} px: the loaded pane shows beside its placeholder`);
        const { unseen } = await column.evaluate(giveFocus);
        if (unseen.length > 0)
          wrong.push(`${width} px: hidden, yet the focus reaches ${unseen.join(', ')}`);

        read.resolve();
        await view.arrived(page).locator('visible=true').first().waitFor();
        await page.evaluate(settle);
        assert.ok((await words()).includes(section.toLowerCase()), 'the loaded pane is not drawn');
        if ((await placeholder.count()) > 0)
          wrong.push(`${width} px: the placeholder shows beside the loaded pane`);
        // Back to list alone takes it on a phone, so more than one shows that the pane does.
        const { count } = await column.evaluate(giveFocus);
        if (count < 2) wrong.push(`${width} px: the keyboard cannot reach the loaded pane`);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });
}
