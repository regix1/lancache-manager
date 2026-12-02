import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { ownPane } from './session-preferences-pane.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On the Users page a person picks a theme for their own session that this window cannot put on
 * screen: it was deleted in another window, or its file cannot be downloaded. The server stores the
 * pick and pushes it back, so the session preferences provider tells the app's theme service of the
 * new choice, while the pane also tries to put the theme on screen. One failed pick is one failure
 * shown, whichever of the push and the pane's own attempt comes first.
 */

const PICKED = 'custom-ocean';
const FAILURE_KEY = 'management.themes.notifications.preferenceChangeFailed';

test('picking your own theme that cannot be put on screen shows the failure once', async () => {
  await withBrowserGlobals(async () => {
    const wrong = [];
    for (const [cause, status] of [
      ['deleted in another window', 404],
      ['whose file the server cannot send', 503]
    ]) {
      for (const order of ordersOf(['server push arrives', 'pane saves the pick'])) {
        const page = await themePage();
        const browserWindow = new EventTarget();
        globalThis.window = browserWindow;
        page.themeService.setupPreferenceListeners();
        page.themeService.currentTheme = customTheme('dark-default');
        page.answerFetch(PICKED, status);
        const shown = [];
        browserWindow.addEventListener('show-toast', (event) => {
          if (event.detail.type === 'error') shown.push(event.detail.message);
        });
        const pane = ownPane((themeId) => page.themeService.setTheme(themeId));
        await quietConsole(async () => {
          for (const step of order) {
            if (step === 'server push arrives') {
              // What the provider sends when the server's push names the stored pick.
              browserWindow.dispatchEvent(
                new CustomEvent('preference-changed', {
                  detail: { key: 'selectedTheme', value: PICKED }
                })
              );
            } else {
              pane.savePreference('selectedTheme', PICKED);
            }
            await turns(6);
          }
        });
        const failures = [...shown, ...pane.notices.map((notice) => notice.message)].filter(
          (message) => message === FAILURE_KEY
        );
        if (failures.length !== 1)
          wrong.push(
            `a theme ${cause}, ${order.join(' then ')}: the failure was shown ${failures.length} times`
          );
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });
});
