import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { moduleUrl } from './transpile-module.mjs';

/**
 * A preferences reset and the read after sign-in both read the stored preferences and then paint
 * the theme they name. A theme chosen in another window and pushed while that read is out is newer
 * than the read, so the window must end on the pushed theme, not on the older one the read names.
 */

const OLDER = 'custom-older';
const NEWER = 'custom-newer';

const PREFERENCES_SERVICE = moduleUrl(
  `export default {
     setPreference: async () => 'saved',
     loadPreferences: () => globalThis.__preferencesRead.promise,
     readPreferences: () => globalThis.__preferencesRead.promise
   };`
);

const CONSTANTS = moduleUrl(
  `export const APP_EVENTS = {
     SHOW_TOAST: 'show-toast',
     PREFERENCE_CHANGED: 'preference-changed',
     PREFERENCES_RESET: 'preferences-reset',
     THEME_CHANGE: 'themechange',
     THEME_PREVIEW_CHANGE: 'themepreviewchange'
   };
   export const PREVIEW_THEME_ID = 'theme-draft-preview';`
);

const READS = [
  {
    label: 'a preferences reset',
    start: (page, browserWindow) => {
      browserWindow.dispatchEvent(new CustomEvent('preferences-reset', { detail: null }));
    }
  },
  {
    label: 'the read after sign-in',
    start: (page) => {
      void page.themeService.reloadThemeAfterAuth(true);
    }
  }
];

test('a theme pushed while a reset or the sign-in read is out stays on screen', async () => {
  try {
    await withBrowserGlobals(async () => {
      globalThis.document = {
        documentElement: { setAttribute: () => undefined },
        getElementById: () => null
      };
      const wrong = [];
      for (const read of READS) {
        const page = await themePage({
          './preferences.service': PREFERENCES_SERVICE,
          '@utils/constants': CONSTANTS
        });
        globalThis.__preferencesRead = deferred();
        const browserWindow = new EventTarget();
        globalThis.window = browserWindow;
        page.themeService.setupPreferenceListeners();
        page.themeService.currentTheme = customTheme('custom-saved');
        await quietConsole(async () => {
          read.start(page, browserWindow);
          await turns(2);
          browserWindow.dispatchEvent(
            new CustomEvent('preference-changed', {
              detail: { key: 'selectedTheme', value: NEWER }
            })
          );
          await turns(2);
          page.answerFetch(NEWER, 200);
          await turns(6);
          globalThis.__preferencesRead.resolve({ selectedTheme: OLDER });
          await turns(6);
          page.answerFetch(OLDER, 200);
          await turns(6);
        });
        const onScreen = page.themeService.getCurrentThemeId();
        if (onScreen !== NEWER)
          wrong.push(`${read.label}: ${onScreen} is on screen while the pushed choice is ${NEWER}`);
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    });
  } finally {
    delete globalThis.__preferencesRead;
  }
});

test('a theme pushed while a reset downloads the theme its row names stays on screen', async () => {
  try {
    await withBrowserGlobals(async () => {
      globalThis.document = {
        documentElement: { setAttribute: () => undefined },
        getElementById: () => null
      };
      const wrong = [];
      for (const pushed of [NEWER, 'dark-default']) {
        const page = await themePage({
          './preferences.service': PREFERENCES_SERVICE,
          '@utils/constants': CONSTANTS
        });
        globalThis.__preferencesRead = deferred();
        const browserWindow = new EventTarget();
        globalThis.window = browserWindow;
        page.themeService.setupPreferenceListeners();
        page.themeService.currentTheme = customTheme('custom-saved');
        await quietConsole(async () => {
          browserWindow.dispatchEvent(new CustomEvent('preferences-reset', { detail: null }));
          await turns(2);
          globalThis.__preferencesRead.resolve({ selectedTheme: OLDER });
          await turns(4);
          browserWindow.dispatchEvent(
            new CustomEvent('preference-changed', {
              detail: { key: 'selectedTheme', value: pushed }
            })
          );
          await turns(2);
          page.answerFetch(NEWER, 200);
          await turns(6);
          page.answerFetch(OLDER, 200);
          await turns(6);
        });
        const onScreen = page.themeService.getCurrentThemeId();
        if (onScreen !== pushed) {
          wrong.push(
            `reset pushing ${pushed}: ${onScreen} is on screen while the pushed choice is ${pushed}`
          );
        }
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    });
  } finally {
    delete globalThis.__preferencesRead;
  }
});
