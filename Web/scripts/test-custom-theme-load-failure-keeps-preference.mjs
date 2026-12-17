import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { customTheme, themeManagerOn } from './theme-page.mjs';
import { loadThemeService } from './transpile-module.mjs';

/**
 * An admin picks a custom theme on Management > Themes and its theme file cannot be loaded: the
 * server answers 503, or 404 because the theme is gone. Nothing new is painted, so the stored theme
 * preference must keep naming the theme the page shows (a reload paints the stored one), the page
 * must not mark the picked theme as the active one, and the user must be told the pick did not
 * take.
 */

const mountManager = async () => {
  const page = { painted: 'dark-default', stored: 'dark-default', failures: [] };
  const themeService = await loadThemeService();
  themeService.applyTheme = (theme) => {
    page.painted = theme.meta.id;
  };
  themeService.getCurrentThemeId = () => page.painted;
  themeService.loadThemes = async () => ({
    themes: [...themeService.getBuiltInThemes(), customTheme('custom-neon')],
    loadError: null
  });
  const { hooks, draw, unmount } = hookStore();
  const Manager = themeManagerOn(hooks, {
    themeService,
    preferencesService: {
      setPreference: async (key, value) => {
        if (key === 'selectedTheme') page.stored = value;
        return 'saved';
      }
    },
    useNotifications: () => ({
      addNotification: (notification) => {
        if (notification.status === 'failed') page.failures.push(notification.message);
      }
    }),
    useErrorHandler: () => ({ notifyError: (message) => page.failures.push(message) }),
    useThemePreview: () => null
  });
  const neonCard = () =>
    elementsIn(draw(() => Manager({ isAdmin: true }))).find(
      (el) => el.type?.name === 'ThemeCard' && el.props.theme.meta.id === 'custom-neon'
    );
  return { page, neonCard, unmount };
};

test('a custom theme whose file cannot be loaded leaves the stored preference on the theme the page shows', async () => {
  const originalFetch = globalThis.fetch;
  const originalWindow = globalThis.window;
  const originalEvent = globalThis.Event;
  globalThis.window = { dispatchEvent: () => true };
  globalThis.Event = class {
    constructor(type) {
      this.type = type;
    }
  };
  try {
    for (const status of [503, 404]) {
      globalThis.fetch = async () => ({ ok: false, status, text: async () => '' });
      const { page, neonCard, unmount } = await mountManager();
      try {
        neonCard();
        await turns(4);
        const card = neonCard();
        assert.ok(card, 'the custom theme must be drawn as a card');
        await quietConsole(() => card.props.onApplyTheme('custom-neon'));
        await turns(4);

        assert.equal(page.painted, 'dark-default', `HTTP ${status}: nothing new can be painted`);
        assert.equal(
          page.stored,
          page.painted,
          `HTTP ${status}: the stored theme preference names ${page.stored} while the page shows ${page.painted}`
        );
        assert.equal(
          neonCard().props.isActive,
          false,
          `HTTP ${status}: the page marks custom-neon as the active theme while it shows ${page.painted}`
        );
        assert.ok(
          page.failures.length > 0,
          `HTTP ${status}: the user is not told the theme could not be applied`
        );
      } finally {
        unmount();
      }
    }
  } finally {
    globalThis.fetch = originalFetch;
    globalThis.window = originalWindow;
    globalThis.Event = originalEvent;
  }
});
