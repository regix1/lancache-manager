import assert from 'node:assert/strict';
import test from 'node:test';
import { eventRow } from './live-refetch-harness.mjs';
import { answers, isFocused, openTab, waitGone } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

/**
 * Two rows with a menu each: with one menu open, the button of the other row opens its own menu and
 * closes the first, and a button still closes the menu it opened.
 */

const t = translator('en');
const MENU = '.am-dropdown:not([data-closing])';
const SESSIONS = '/api/prefill-admin/sessions';
const at = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();

const LISTS = {
  'event list': {
    row: '.event-list-row',
    open: async (browser, width) => {
      const opened = await openTab(browser, {
        width,
        language: 'en',
        route: server({
          ...answers(),
          '/api/events': [
            eventRow(1, 'LAN one', at(-3600), at(3600)),
            eventRow(2, 'LAN two', at(-3600), at(7200))
          ],
          '/api/events/active': []
        }),
        tab: 'events',
        shown: '.calendar-controls'
      });
      await opened.page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
      return opened;
    }
  },
  'session rows': {
    row: '.session-row',
    open: (browser, width) =>
      openTab(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'prefill-sessions' },
        route: server({
          ...answers(),
          [SESSIONS]: {
            sessions: [1, 2].map((id) => ({
              id,
              sessionId: `session-${id}`,
              containerName: `prefill-steam-${id}`,
              accountUsername: 'uitest-admin',
              status: 'Active',
              isAuthenticated: true,
              createdAtUtc: at(-3600 * id),
              expiresAtUtc: at(3600),
              isLive: true,
              platform: 'Steam',
              username: `steamuser${id}`
            })),
            totalCount: 2,
            page: 1,
            pageSize: 20
          },
          [`${SESSIONS}/active`]: []
        }),
        tab: 'management',
        shown: '.session-row'
      })
  }
};

for (const [name, { row, open }] of Object.entries(LISTS))
  for (const width of [1440, 390])
    test(
      `${name} at ${width} px: the button of another row leaves only its own menu open`,
      { skip: !process.env.PLAYWRIGHT_PATH },
      async () => {
        await withBrowser(async (browser) => {
          const { context, page } = await open(browser, width);
          try {
            const buttons = page
              .locator(row)
              .getByRole('button', { name: t('common.moreActions'), exact: true });
            await buttons.nth(1).waitFor();
            assert.equal(await buttons.count(), 2, 'each row draws one menu button');
            const openStates = () =>
              buttons.evaluateAll((found) =>
                found.map((button) => button.getAttribute('aria-expanded'))
              );
            // The first menu can cover the second button, so the press goes to the button itself.
            const press = (button) =>
              button.evaluate((element) => {
                element.dispatchEvent(new globalThis.MouseEvent('mousedown', { bubbles: true }));
                element.focus();
                element.click();
              });

            await press(buttons.nth(0));
            assert.deepEqual(await openStates(), ['true', 'false']);
            await press(buttons.nth(1));
            assert.deepEqual(await openStates(), ['false', 'true'], 'both menus are open');
            assert.equal(await page.locator(MENU).count(), 1);
            assert.equal(await isFocused(buttons.nth(1)), true, 'the focus left the second button');

            await press(buttons.nth(1));
            await waitGone(page, '.am-dropdown');
            assert.deepEqual(await openStates(), ['false', 'false'], 'the own button closes it');
            assert.equal(await isFocused(buttons.nth(1)), true);
          } finally {
            await context.close();
          }
        });
      }
    );
