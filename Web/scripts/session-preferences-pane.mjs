/**
 * One session's preferences pane (Users > a session) drawn whole on its own hook store. A test
 * passes the session, the viewer's role, the pane's server calls, the copy of the session's
 * preferences the app already holds and the translator; the pane's own controls come back as the
 * stand-ins it was drawn with, so the test reads their props.
 */

import assert from 'node:assert/strict';
import React from 'react';
import { eventHub, hookStore, saveFailure, turn } from './component-hooks.mjs';
import { elementsIn, featureTree, inert } from './component-tree.mjs';
import { failedWith } from './failure-attempt.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  declaredValue,
  liftConstArrow,
  make,
  moduleUrl
} from './transpile-module.mjs';

const {
  changeFailure,
  getErrorMessage: shippedGetErrorMessage,
  isUnansweredError
} = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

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

/**
 * The viewer's own preferences pane over a server that stores each PUT and answers each GET.
 * `ownThemeService` replaces the stand-in theme service whose switch saves all succeed.
 */
export const ownPane = (themeDownload, ownThemeService = null) => {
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
    ApiService: {
      getSessionPreferences: async () => ({ ...server.current }),
      updateSessionPreference: async (_id, key, value) => {
        server.current = { ...server.current, [key]: value };
      },
      setSessionRefreshRate: async () => undefined
    },
    themeService: ownThemeService ?? {
      setTheme: themeDownload,
      setSharpCorners: async () => 'saved',
      setDisableTooltips: async () => 'saved',
      setPicsAlwaysVisible: async () => 'saved',
      setDisableStickyNotifications: async () => 'saved'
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
  t = (key) => key,
  getErrorMessage = shippedGetErrorMessage,
  notifyError = () => undefined,
  guestDefaultsLoaded = true,
  systemRate = 'STANDARD'
}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  globalThis.fetch = () => new Promise(() => undefined);
  const controls = Object.fromEntries(CONTROLS.map((name) => [name, inert(name)]));
  const { Root: Pane } = await featureTree(PANE, 'SessionPreferences', {
    React: { ...React, ...hooks },
    ...hooks,
    useSyncExternalStore: hooks.useSyncExternalStore ?? ((_subscribe, read) => read()),
    useTranslation: () => ({ t }),
    useSignalR: () => hub,
    useReconnectRefetch: () => undefined,
    useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', hooks),
    useSessionPreferences: () => ({ getSessionPreferences: () => cached }),
    useErrorHandler: () => ({ notifyError }),
    useSaveFailure: saveFailure(hooks, notifyError),
    useDefaultGuestPreferences: () => ({ prefs: { allowedTimeFormats: [] } }),
    useAuth: () => ({ sessionType: viewer }),
    useRefreshRate: () => ({ systemRate }),
    changeFailure,
    getErrorMessage,
    isUnansweredError,
    failedWith,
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
    guestDefaultsLoaded,
    guestThreadDefaults: {
      values: prefillServiceRecord(() => null),
      error: null,
      retrying: false,
      retry: async () => undefined
    }
  };
  const view = (nextSession) => {
    if (nextSession !== undefined) props.session = nextSession;
    return draw(() => Pane(props));
  };
  const settle = async () => {
    for (let step = 0; step < 10; step += 1) {
      await turn();
      view();
    }
  };
  return { view, settle, unmount, hub, ...controls };
};

const PREFERENCES_SECTION = 'user.panes.sections.prefs';

/** The drawn `PaneSettingRow` whose label is `label`, or undefined. */
export const rowFor = (PaneSettingRow, tree, label) =>
  elementsIn(tree).find(
    (element) => element.type === PaneSettingRow && element.props.label === label
  );

/** A guest's session row with no prefill access, plus `changes`. */
export const guestSession = (changes) => ({
  id: 'guest-1',
  sessionType: 'guest',
  isCurrentSession: false,
  ...Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionEnabledField, false])),
  ...changes
});

/** A stored preferences row as the server sends it, with every admin-only column empty. */
export const storedRow = (changes = {}) => ({
  ...DEFAULT_PREFERENCES,
  steamMaxThreadCount: null,
  epicMaxThreadCount: null,
  xboxMaxThreadCount: null,
  battleNetMaxThreadCount: null,
  riotMaxThreadCount: null,
  ...changes
});

/** The text written anywhere inside a node. */
const textOf = (node) =>
  typeof node === 'string'
    ? node
    : Array.isArray(node)
      ? node.map(textOf).join('')
      : React.isValidElement(node)
        ? textOf(node.props.children)
        : '';

/**
 * One session's preferences pane over a server that holds one row. Reads answer at once; every
 * write stays open until the test releases it, and a released write is what the server stores.
 */
export const mountPane = async (session, row) => {
  const server = { stored: storedRow(row) };
  const writes = [];
  const held = (name, args, store) =>
    new Promise((resolve, reject) => {
      writes.push({
        name,
        args,
        open: true,
        release: () => {
          store();
          resolve(undefined);
        },
        fail: () => reject(new Error('refused'))
      });
    });
  const api = new Proxy(
    {
      getFetchOptions: () => ({}),
      getSessionPreferences: async () => ({ ...server.stored }),
      updateSessionPreference: (id, key, value) =>
        held('updateSessionPreference', [id, key, value], () => {
          server.stored = { ...server.stored, [key]: value };
        }),
      setSessionRefreshRate: (id, rate) =>
        held('setSessionRefreshRate', [id, rate], () => {
          server.stored = { ...server.stored, refreshRate: rate === '' ? null : rate };
        })
    },
    {
      get: (target, key) =>
        key in target ? target[key] : (...args) => held(String(key), args, () => undefined)
    }
  );
  // The guest's thread defaults are read with fetch, which the mount holds forever, so the rows
  // show no default.
  const notices = [];
  const {
    view,
    settle,
    unmount,
    hub,
    ToggleSwitch,
    Button,
    PaneSection,
    PaneSettingRow,
    SaveBar,
    LoadingSpinner
  } = await mountSessionPreferencesPane({
    session,
    viewer: 'admin',
    api,
    notifyError: (title, reason) => notices.push({ title, reason })
  });
  const section = (tree, title) =>
    elementsIn(tree).filter(
      (element) => element.type === PaneSection && element.props.title === title
    )[0];
  const rowLabels = (tree) =>
    elementsIn(section(tree, PREFERENCES_SECTION))
      .filter((element) => element.type === PaneSettingRow)
      .map((element) => element.props.label);
  const rowSwitch = (tree, label) => {
    const row = rowFor(PaneSettingRow, tree, label);
    assert.ok(row, `the pane draws no ${label} row`);
    return elementsIn(row).filter((element) => element.type === ToggleSwitch)[0].props;
  };
  /** The pane's one Save, in the save bar under its sections. */
  const saveButton = (tree) =>
    elementsIn(tree).filter(
      (element) => element.type === SaveBar && element.props.label === 'common.save'
    )[0]?.props;
  /** Whether any control of the preferences section other than its Save button shows busy. */
  const rowsBusy = (tree) => {
    const prefs = section(tree, PREFERENCES_SECTION);
    return (
      elementsIn(prefs).filter((element) => element.type === LoadingSpinner).length > 0 ||
      elementsIn(prefs).filter(
        (element) =>
          element.props.loading === true &&
          !(element.type === Button && textOf(element) === 'common.save')
      ).length > 0
    );
  };
  /** Releases every open write, oldest first, until none is left. */
  const releaseWrites = async () => {
    for (let step = 0; step < 10; step += 1) {
      const next = writes.find((write) => write.open);
      if (!next) return;
      next.open = false;
      next.release();
      await settle();
    }
  };
  /** Another window stores a change of this session and the server announces the stored row. */
  const pushFromAnotherWindow = (changes) => {
    server.stored = { ...server.stored, ...changes };
    hub.deliver('UserPreferencesUpdated', {
      sessionId: session.id,
      preferences: { ...server.stored }
    });
  };
  return {
    server,
    writes,
    notices,
    view,
    settle,
    unmount,
    section,
    rowLabels,
    rowSwitch,
    saveButton,
    rowsBusy,
    releaseWrites,
    pushFromAnotherWindow
  };
};
