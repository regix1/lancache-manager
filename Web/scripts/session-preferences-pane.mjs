/**
 * One session's preferences pane (Users > a session) drawn whole on its own hook store. A test
 * passes the session, the viewer's role, the pane's server calls, the copy of the session's
 * preferences the app already holds and the translator; the pane's own controls come back as the
 * stand-ins it was drawn with, so the test reads their props.
 */

import React from 'react';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  declaredValue,
  liftConstArrow,
  moduleUrl
} from './transpile-module.mjs';

const PANE = 'src/components/features/user/SessionPreferences.tsx';
export const SAVE_FAILED_KEY = 'activeSessions.errors.savePreferences';

/** A React state slot whose setter takes a value or an updater, as `useState`'s does. */
const slot = (initial) => {
  const box = { value: initial };
  box.set = (next) => {
    box.value = typeof next === 'function' ? next(box.value) : next;
  };
  return box;
};

/** The viewer's own preferences pane over a server that stores each PUT and answers each GET. */
export const ownPane = (themeDownload) => {
  const stored = declaredValue('src/types/userPreferences.ts', 'DEFAULT_PREFERENCES');
  const server = { current: { ...stored, selectedTheme: 'dark-default' } };
  const shown = slot({ ...server.current });
  const notices = [];
  const bindings = {
    session: { id: 'own-session', isCurrentSession: true, sessionType: 'admin' },
    writeChainRef: { current: Promise.resolve() },
    confirmedRef: { current: { ...server.current } },
    pendingRef: { current: new Map() },
    pendingTotalRef: { current: 0 },
    clickCountRef: { current: 0 },
    reloadOwedRef: { current: false },
    reloadPrefs: async () => undefined,
    setPrefs: shown.set,
    setSavingField: () => undefined,
    ApiService: {
      getSessionPreferences: async () => ({ ...server.current }),
      saveSessionPreferences: async (_id, body) => {
        server.current = { ...body };
      },
      setSessionRefreshRate: async () => undefined
    },
    themeService: {
      setTheme: themeDownload,
      setSharpCorners: async () => true,
      setDisableTooltips: async () => true,
      setPicsAlwaysVisible: async () => true,
      setDisableStickyNotifications: async () => true
    },
    notifyError: (message, error) => notices.push({ message, error }),
    t: (key) => key
  };
  // The row's write runs in `writePreference`; a rejection is reported the way the pane's Save does.
  bindings.writePreference = bindLifted(liftConstArrow(PANE, 'writePreference'), bindings);
  const savePreference = (key, value) =>
    void bindings
      .writePreference(key, value)
      .catch((error) => bindings.notifyError(SAVE_FAILED_KEY, error));
  return { server, shown, notices, savePreference };
};

export const { DEFAULT_PREFERENCES } = await import(
  await compileToUrl('../src/types/userPreferences.ts')
);
export const { PREFILL_SERVICES, prefillServiceRecord } = await import(
  await compileTree(
    '../src/components/features/prefill/hooks/prefillServiceConfig.ts',
    Object.fromEntries(
      ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
        `@components/ui/${name}`,
        moduleUrl(`export const ${name} = () => null;`)
      ])
    )
  )
);

const CONTROLS = [
  'ToggleSwitch',
  'Button',
  'EnhancedDropdown',
  'MultiSelectDropdown',
  'PaneSection',
  'PaneSettingRow',
  'SaveBar',
  'LoadingSpinner'
];

/**
 * The shipped pane for `session`, seen by a viewer of role `viewer`.
 *
 * @param {{ session: object, viewer: string, api: object, cached?: object | null,
 *   t?: (key: string, options?: object) => string }} values The session drawn, the viewer's role,
 *   the pane's `ApiService`, the app's copy of the session's preferences (null when it holds none),
 *   and the translator (keys come back unchanged by default).
 * @returns {Promise<{ view: () => unknown, settle: () => Promise<void>, hub: object }>} The pane
 *   drawn now, a wait that draws it after each turn, the live connection it listens on, and one
 *   stand-in per control in `CONTROLS`, by name.
 */
export const mountSessionPreferencesPane = async ({
  session,
  viewer,
  api,
  cached = null,
  t = (key) => key
}) => {
  const { hooks, draw } = hookStore();
  const hub = eventHub();
  globalThis.fetch = () => new Promise(() => undefined);
  const controls = Object.fromEntries(CONTROLS.map((name) => [name, inert(name)]));
  const { Root: Pane } = await featureTree(PANE, 'SessionPreferences', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t }),
    useSignalR: () => hub,
    useReconnectRefetch: () => undefined,
    useSessionPreferences: () => ({ getSessionPreferences: () => cached }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useDefaultGuestPreferences: () => ({ prefs: { allowedTimeFormats: [] } }),
    useAuth: () => ({ sessionType: viewer }),
    useRefreshRate: () => ({ systemRate: 'STANDARD' }),
    getErrorMessage: (error) => error.message,
    assertOk: async () => undefined,
    isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
    ApiService: api,
    themeService: {},
    DEFAULT_PREFERENCES,
    PREFILL_SERVICES,
    prefillServiceRecord,
    ...controls
  });
  const props = {
    session,
    availableThemes: [{ id: 'dark-default', name: 'Dark' }],
    defaultGuestTheme: 'dark-default',
    defaultGuestRefreshRate: 'STANDARD',
    guestDefaultsLoaded: true,
    guestThreadDefaults: {
      values: prefillServiceRecord(() => null),
      error: null,
      retrying: false,
      retry: async () => undefined
    }
  };
  const view = () => draw(() => Pane(props));
  const settle = async () => {
    for (let step = 0; step < 10; step += 1) {
      await turn();
      view();
    }
  };
  return { view, settle, hub, ...controls };
};
