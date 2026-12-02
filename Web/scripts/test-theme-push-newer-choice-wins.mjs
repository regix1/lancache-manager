import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Two theme choices made in other windows reach this window close together: an older custom theme
 * whose file is still downloading, then a newer one. The window must end on the newer choice, the
 * one the server stores, and must not show a failure for the older choice when the newer one is on
 * screen. The two theme files answer in every order, with the older one arriving or failing.
 */

const OLDER = 'custom-older';
const NEWER = 'custom-newer';

test('two theme choices pushed close together leave the newer one on screen with no failure for the older', async () => {
  await withBrowserGlobals(async () => {
    const wrong = [];
    for (const olderAnswer of [200, 404]) {
      for (const order of ordersOf([OLDER, NEWER])) {
        const page = await themePage();
        const browserWindow = new EventTarget();
        globalThis.window = browserWindow;
        page.themeService.setupPreferenceListeners();
        page.themeService.currentTheme = customTheme('custom-saved');
        const toasts = [];
        browserWindow.addEventListener('show-toast', (event) => toasts.push(event.detail));
        await quietConsole(async () => {
          for (const value of [OLDER, NEWER]) {
            browserWindow.dispatchEvent(
              new CustomEvent('preference-changed', { detail: { key: 'selectedTheme', value } })
            );
            await turns(2);
          }
          for (const id of order) {
            page.answerFetch(id, id === OLDER ? olderAnswer : 200);
            await turns(6);
          }
        });
        const label = `the older theme ${olderAnswer === 200 ? 'arrives' : 'was deleted'}, files answer ${order.join(' then ')}`;
        const onScreen = page.themeService.getCurrentThemeId();
        if (onScreen !== NEWER)
          wrong.push(`${label}: ${onScreen} is on screen while the stored choice is ${NEWER}`);
        const errors = toasts
          .filter((toast) => toast.type === 'error')
          .map((toast) => toast.message);
        if (errors.length > 0)
          wrong.push(`${label}: showed ${JSON.stringify(errors)} although ${NEWER} is the choice`);
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });
});
