import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  SELECTED_THEME,
  themeManagerOn,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { moduleUrl } from './transpile-module.mjs';

/**
 * A theme the page cannot put on screen (deleted on the server, a file the server still holds that
 * cannot be read, or a server that does not answer) leaves the person's stored choice as it was and
 * tells them so: stopping a preview, closing an editor, signing in, saving an edited theme and a
 * theme chosen in another window each report the failure instead of storing a different theme or
 * reloading the page with no message.
 */

const PREFERENCES_SERVICE = moduleUrl(
  `export default {
     setPreference: async (key, value) => {
       globalThis.__themePreferenceSaves.push([key, value]);
       return 'saved';
     },
     loadPreferences: async () => globalThis.__themeServerPreferences
   };`
);

// The server answers every theme fetch from `answers` (theme id or `guest` to an answer); a theme
// id it does not list was deleted (404).
const serverAnswering = (answers) => {
  globalThis.fetch = async (url) => {
    const id = String(url).split('/themes/').at(-1).replace('preferences/', '');
    return answers[id] ?? bareAnswer(404);
  };
};

// A theme file the server still holds that is not a theme: the HTML an unhealthy proxy sends with 200.
const UNREADABLE = bareAnswer(200);

// Runs `run` with every unhandled rejection it leaves behind listed.
const withUnhandledRejections = async (run) => {
  const unhandled = [];
  const record = (reason) => unhandled.push(String(reason));
  // The test runner's own listener would end the test at the rejection, before its asserts run
  const runnerListeners = process.listeners('unhandledRejection');
  process.removeAllListeners('unhandledRejection');
  process.on('unhandledRejection', record);
  try {
    await run();
    await turns(6);
  } finally {
    process.off('unhandledRejection', record);
    for (const listener of runnerListeners) process.on('unhandledRejection', listener);
  }
  return unhandled;
};

test('a theme to return to that cannot be read keeps the stored choice when a preview stops, an editor closes or the person signs in', async () => {
  await withBrowserGlobals(async () => {
    globalThis.window = new EventTarget();
    globalThis.__themePreferenceSaves = [];
    const failures = [];

    {
      const page = await themePage();
      page.store.setItem(SELECTED_THEME, 'custom-saved');
      page.themeService.setOriginalThemeBeforePreview('custom-saved');
      page.themeService.setPreviewTheme('custom-neon');
      serverAnswering({ 'custom-saved': UNREADABLE });
      let reported = false;
      await quietConsole(() => page.themeService.stopPreview().catch(() => (reported = true)));
      if (page.store.getItem(SELECTED_THEME) !== 'custom-saved') {
        failures.push(
          `stopping a preview stored ${page.store.getItem(SELECTED_THEME)} over the unreadable custom-saved`
        );
      }
      if (!reported) failures.push('stopping a preview did not report the unreadable custom-saved');
    }

    {
      const page = await themePage();
      page.store.setItem(SELECTED_THEME, 'custom-saved');
      page.themeService.currentTheme = customTheme('theme-draft-preview');
      serverAnswering({ 'custom-saved': UNREADABLE });
      let reported = false;
      await quietConsole(() =>
        page.themeService
          .restoreTheme('custom-saved', 'theme-draft-preview')
          .catch(() => (reported = true))
      );
      if (page.store.getItem(SELECTED_THEME) !== 'custom-saved') {
        failures.push(
          `closing an editor stored ${page.store.getItem(SELECTED_THEME)} over the unreadable custom-saved`
        );
      }
      if (!reported) failures.push('closing an editor did not report the unreadable custom-saved');
      if (page.themeService.getCurrentThemeId() === 'theme-draft-preview') {
        failures.push('closing an editor left the draft colors on screen');
      }
    }

    for (const [label, answer] of [
      ['unreadable', UNREADABLE],
      ['deleted', bareAnswer(404)]
    ]) {
      globalThis.__themePreferenceSaves = [];
      globalThis.__themeServerPreferences = { selectedTheme: 'custom-saved' };
      const page = await themePage({ './preferences.service': PREFERENCES_SERVICE });
      // The page load showed, and stored, the theme this browser chose before signing in
      page.themeService.applyTheme(
        page.themeService.getBuiltInThemes().find((theme) => theme.meta.id === 'light-default')
      );
      serverAnswering({ 'custom-saved': answer });
      await quietConsole(() => page.themeService.reloadThemeAfterAuth(true));
      if (globalThis.__themePreferenceSaves.length > 0) {
        failures.push(
          `signing in with the ${label} server choice custom-saved saved ${JSON.stringify(globalThis.__themePreferenceSaves)}`
        );
      }
      if (page.themeService.getCurrentThemeId() !== page.painted.at(-1)) {
        failures.push(
          `signing in with the ${label} server choice custom-saved names ${page.themeService.getCurrentThemeId()} while ${page.painted.at(-1)} is on screen`
        );
      }
    }

    delete globalThis.__themePreferenceSaves;
    delete globalThis.__themeServerPreferences;
    assert.deepEqual(failures, []);
  });
});

test('saving an edited theme that was deleted in another window during the save shows a failure and does not reload the page', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    for (const edited of [
      customTheme('custom-neon'),
      {
        ...customTheme('community-neon'),
        meta: { ...customTheme('community-neon').meta, isCommunityTheme: true }
      }
    ]) {
      let reloads = 0;
      globalThis.window = Object.assign(new EventTarget(), {
        location: { reload: () => (reloads += 1) }
      });
      const page = await themePage();
      // The theme being edited is the one on screen
      page.themeService.currentTheme = edited;
      page.themeService.loadThemes = async () => ({
        themes: [...page.themeService.getBuiltInThemes(), edited],
        loadError: null
      });
      // The upload is accepted; the saved theme is gone by the time the page downloads it
      let uploads = 0;
      serverAnswering({
        get upload() {
          uploads += 1;
          return reply(200, {});
        }
      });
      const notified = [];
      const { hooks, draw, unmount } = hookStore();
      const Manager = themeManagerOn(hooks, {
        themeService: page.themeService,
        preferencesService: { setPreference: async () => 'saved' },
        ApiService: { getFetchOptions: (options) => options },
        useNotifications: () => ({ addNotification: (notice) => notified.push([notice.message]) }),
        useErrorHandler: () => ({ notifyError: (...args) => notified.push(args) }),
        useSessionPreferences: () => ({
          currentPreferences: { selectedTheme: edited.meta.id },
          setOptimisticPreference: () => undefined
        }),
        useThemePreview: () => null
      });
      const drawn = () => elementsIn(draw(() => Manager({ isAdmin: true })));
      try {
        drawn();
        await turns(4);
        const card = drawn().find(
          (el) => el.type?.name === 'ThemeCard' && el.props.theme.meta.id === edited.meta.id
        );
        card.props.onEdit(edited);
        const editor = drawn().find((el) => el.type?.name === 'EditThemeModal');
        await quietConsole(async () => {
          await editor.props.onSave();
          await turns(4);
        });
        assert.equal(uploads, 1, `saving ${edited.meta.id} must send its upload`);
        if (reloads > 0) failures.push(`saving ${edited.meta.id} reloaded the page`);
        const shown = notified.map(([message]) => message);
        if (notified.length === 0) failures.push(`saving ${edited.meta.id} showed no failure`);
        else if (
          shown.length !== 1 ||
          shown[0] !== 'management.themes.notifications.updateFailed'
        ) {
          failures.push(
            `saving ${edited.meta.id} showed ${JSON.stringify(shown)} where only the update failure is due`
          );
        }
      } finally {
        unmount();
      }
    }
    assert.deepEqual(failures, []);
  });
});

test('a theme chosen in another window that cannot be put on screen tells this window, with no unhandled rejection', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    for (const [label, value, answers] of [
      ['a deleted theme', 'custom-gone', {}],
      ['a guest default that was deleted', null, { guest: reply(200, { themeId: 'custom-gone' }) }],
      ['a theme the server could not send', 'custom-down', { 'custom-down': bareAnswer(503) }],
      ['a guest default the server could not send', null, { guest: bareAnswer(503) }]
    ]) {
      const page = await themePage();
      const browserWindow = new EventTarget();
      globalThis.window = browserWindow;
      page.themeService.setupPreferenceListeners();
      page.themeService.currentTheme = customTheme('custom-saved');
      serverAnswering(answers);
      const toasts = [];
      browserWindow.addEventListener('show-toast', (event) => toasts.push(event.detail));
      const unhandled = await withUnhandledRejections(() =>
        quietConsole(async () => {
          browserWindow.dispatchEvent(
            new CustomEvent('preference-changed', { detail: { key: 'selectedTheme', value } })
          );
          await turns(6);
        })
      );
      if (unhandled.length > 0) failures.push(`${label} left an unhandled rejection: ${unhandled}`);
      const errors = toasts.filter((toast) => toast.type === 'error').length;
      if (errors === 0) failures.push(`${label} showed no failure`);
      else if (errors > 1) failures.push(`${label} showed ${errors} failures where one is due`);
      if (page.themeService.getCurrentThemeId() !== 'custom-saved') {
        failures.push(`${label} changed the theme on screen`);
      }
    }
    assert.deepEqual(failures, []);
  });
});
