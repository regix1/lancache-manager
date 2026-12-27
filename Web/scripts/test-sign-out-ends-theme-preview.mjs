import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { customTheme, SELECTED_THEME, themePage } from './theme-page.mjs';
import { make, moduleUrl } from './transpile-module.mjs';

const APP_PATH = 'src/App.tsx';
const PREVIEW_KEY = 'lancache_preview_theme';
const ORIGINAL_KEY = 'lancache_original_theme_before_preview';

/**
 * Signing out during a theme preview stops the preview before the next session loads its theme, so
 * a guest session that signs in afterwards shows the guest's theme with no preview badge and no
 * leftover preview storage keys.
 */
const mountAppWithThemeService = async (authState, page) => {
  const baseFetch = globalThis.fetch;
  globalThis.window = Object.assign(new EventTarget(), {
    location: { pathname: '/', search: '', href: 'http://lancache.test/' },
    history: { replaceState: () => undefined }
  });
  globalThis.fetch = (url, options) => {
    const target = String(url);
    if (target.includes('/api/depots/status')) {
      return Promise.resolve(reply(200, { database: { totalMappings: 1 } }));
    }
    if (target.includes('/themes/preferences/guest')) {
      return Promise.resolve(reply(200, { themeId: 'custom-guest' }));
    }
    return baseFetch(url, options);
  };

  const { hooks, draw } = hookStore();
  const signalR = { on: () => undefined, off: () => undefined, isConnected: true };
  const AppContent = make(APP_PATH, 'AppContent', {
    ...withStubs(APP_PATH, {}),
    React: { ...React, ...hooks },
    ...hooks,
    require: () => ({}),
    lazy: () => stub('LazyTab'),
    Suspense: stub('Suspense'),
    useTranslation: () => ({ t: (key) => key }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useSetupStatus: () => ({
      setupStatus: {
        isCompleted: true,
        hasProcessedLogs: true,
        accountExists: true,
        needsPostgresCredentials: false,
        mainAdminRecoveryAvailable: false
      },
      isLoading: false
    }),
    useAuth: () => authState,
    useExitPresence: (open) => ({ present: open, closing: false }),
    useSteamWebApiStatus: () => ({ status: null, refresh: async () => undefined }),
    useSteamAuth: () => ({ refreshSteamAuth: async () => undefined }),
    useDockerSocket: () => ({
      isDockerAvailable: true,
      error: null,
      refreshDockerStatus: async () => undefined
    }),
    useSignalR: () => signalR,
    useConfig: () => ({ refreshConfig: async () => undefined }),
    usesOidc: () => false,
    isAdminAccountRequired: () => false,
    isAbortError: () => false,
    ApiService: {
      getFetchOptions: (options) => ({ ...options }),
      getSchedules: async () => []
    },
    themeService: page.themeService,
    preferencesService: { setupSignalRListener: () => () => undefined },
    sessionStore: {
      getItem: () => null,
      setItem: () => undefined,
      removeItem: () => undefined
    },
    APP_EVENTS: { NAVIGATE_TO_TAB: 'navigate-to-tab', SHOW_FULL_SCAN_MODAL: 'show-full-scan' }
  });

  const render = async () => {
    draw(() => AppContent({}));
    await turns(6);
  };
  await render();
  return { render };
};

test('signing out during a theme preview clears the preview before a guest signs in', async () => {
  const adminAuth = {
    authMode: 'authenticated',
    sessionId: 'admin-session',
    hasSession: true,
    isLoading: false,
    refreshAuth: async () => undefined,
    prefillEnabled: true,
    authenticationEnabled: true,
    accountMode: 'password',
    sessionType: 'admin'
  };
  globalThis.__signOutPreviewAuth = {
    authMode: 'authenticated',
    sessionId: 'admin-session',
    isAuthenticated: true
  };
  globalThis.__signOutPreviewPrefs = {
    readPreferences: async () => ({ selectedTheme: null })
  };

  try {
    const page = await themePage({
      './auth.service': moduleUrl('export default globalThis.__signOutPreviewAuth;'),
      './preferences.service': moduleUrl('export default globalThis.__signOutPreviewPrefs;')
    });
    page.answerFetch('custom-neon', 200);
    page.answerFetch('custom-guest', 200);
    const app = await mountAppWithThemeService(adminAuth, page);

    const originalTheme = await page.themeService.getTheme('light-default');
    page.themeService.applyTheme(originalTheme);
    page.themeService.setOriginalThemeBeforePreview('light-default');
    page.themeService.setPreviewTheme('custom-neon');
    page.themeService.applyTheme(customTheme('custom-neon'));
    assert.equal(page.store.getItem(PREVIEW_KEY), 'custom-neon');
    assert.equal(page.store.getItem(SELECTED_THEME), 'custom-neon');
    assert.equal(page.themeService.getPreviewShownHere(), 'custom-neon');

    Object.assign(adminAuth, {
      authMode: 'unauthenticated',
      sessionId: null,
      hasSession: false,
      prefillEnabled: false,
      sessionType: null
    });
    Object.assign(globalThis.__signOutPreviewAuth, {
      authMode: 'unauthenticated',
      sessionId: null,
      isAuthenticated: false
    });
    await app.render();

    assert.equal(page.store.getItem(PREVIEW_KEY), null, 'lancache_preview_theme survived sign-out');
    assert.equal(
      page.store.getItem(ORIGINAL_KEY),
      null,
      'lancache_original_theme_before_preview survived sign-out'
    );
    assert.equal(
      page.store.getItem(SELECTED_THEME),
      'light-default',
      'sign-out left the preview stored as the selected theme'
    );
    assert.equal(page.themeService.getPreviewShownHere(), null, 'preview badge survived sign-out');

    Object.assign(adminAuth, {
      authMode: 'guest',
      sessionId: 'guest-session',
      hasSession: true,
      sessionType: 'guest'
    });
    Object.assign(globalThis.__signOutPreviewAuth, {
      authMode: 'guest',
      sessionId: 'guest-session',
      isAuthenticated: true
    });
    await app.render();

    assert.equal(
      page.painted.at(-1),
      'custom-guest',
      'guest session painted the previous preview instead of the guest theme'
    );
    assert.equal(
      page.themeService.getPreviewShownHere(),
      null,
      'guest session shows a preview badge'
    );
    assert.equal(page.store.getItem(PREVIEW_KEY), null, 'lancache_preview_theme is still stored');
    assert.equal(
      page.store.getItem(ORIGINAL_KEY),
      null,
      'lancache_original_theme_before_preview is still stored'
    );
  } finally {
    delete globalThis.window;
    delete globalThis.fetch;
    delete globalThis.__signOutPreviewAuth;
    delete globalThis.__signOutPreviewPrefs;
  }
});

test('a failing stopPreview during sign-out is caught and logged', async () => {
  const authState = {
    authMode: 'authenticated',
    sessionId: 'admin-session',
    hasSession: true,
    isLoading: false,
    refreshAuth: async () => undefined,
    prefillEnabled: true,
    authenticationEnabled: true,
    accountMode: 'password',
    sessionType: 'admin'
  };
  globalThis.__signOutPreviewAuth = {
    authMode: 'authenticated',
    sessionId: 'admin-session',
    isAuthenticated: true
  };
  globalThis.__signOutPreviewPrefs = {
    readPreferences: async () => ({ selectedTheme: null })
  };

  try {
    const page = await themePage({
      './auth.service': moduleUrl('export default globalThis.__signOutPreviewAuth;'),
      './preferences.service': moduleUrl('export default globalThis.__signOutPreviewPrefs;')
    });
    page.answerFetch('custom-original', 503);
    const app = await mountAppWithThemeService(authState, page);

    page.themeService.setOriginalThemeBeforePreview('custom-original');
    page.themeService.setPreviewTheme('custom-neon');
    page.themeService.applyTheme(customTheme('custom-neon'));

    Object.assign(authState, {
      authMode: 'unauthenticated',
      sessionId: null,
      hasSession: false,
      prefillEnabled: false,
      sessionType: null
    });
    const logged = [];
    const originalError = console.error;
    console.error = (...args) => logged.push(args);
    try {
      await app.render();
    } finally {
      console.error = originalError;
    }
    assert.ok(
      logged.some((entry) => String(entry[0]).includes('Failed to stop theme preview')),
      'a rejected stopPreview was not caught and logged on sign-out'
    );
  } finally {
    delete globalThis.window;
    delete globalThis.fetch;
    delete globalThis.__signOutPreviewAuth;
    delete globalThis.__signOutPreviewPrefs;
  }
});
