import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, saveFailure } from './component-hooks.mjs';
import { inert as stub, withStubs } from './component-tree.mjs';
import { changeFailure, failedWith } from './failure-attempt.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { compileTree, declaredValue, englishI18n, make, moduleUrl } from './transpile-module.mjs';

/** The shipped error helpers, their text read as its key the way `mountPane` reads the pane's. */
const { getChangeErrorMessage, getErrorMessage, isTimeoutError, isUnansweredError } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

const GUEST_PANE = 'src/components/features/user/GuestConfiguration.tsx';
const SAVE_TIMEOUT_MS = (
  await shippedUtils(GUEST_PANE, {
    '@/i18n': englishI18n,
    '@services/auth.service': moduleUrl('export default { sessionId: null };')
  })
)('SAVE_TIMEOUT_MS');
const MAX_THREAD_VALUE = declaredValue(
  'src/components/features/prefill/hooks/prefillConstants.ts',
  'MAX_THREAD_VALUE'
);

/** The service icons are drawings; the pane only passes them on. */
const serviceIcons = Object.fromEntries(
  ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
    `@components/ui/${name}`,
    moduleUrl(`export const ${name} = () => null;`)
  ])
);

const [
  onOff,
  threads,
  timeFormats,
  userTypes,
  guestPrefill,
  prefillServices,
  timezone,
  pending,
  drafts,
  preferenceDraftUtils
] = await Promise.all(
  [
    '../src/components/features/user/onOffOptions.ts',
    '../src/components/features/user/threadOptions.ts',
    '../src/components/features/user/timeFormatOptions.ts',
    '../src/components/features/user/types.ts',
    '../src/components/features/user/guestPrefillConfig.ts',
    '../src/components/features/prefill/hooks/prefillServiceConfig.ts',
    '../src/contexts/TimezoneContext.types.ts',
    '../src/utils/pendingPreferences.ts',
    '../src/components/features/user/draftEdits.ts',
    '../src/components/features/user/preferenceDraftUtils.ts'
  ].map(async (path) => import(await compileTree(path, serviceIcons)))
);

/**
 * The shipped Guest access pane on `hooks`, reading its text through `t`. Every other import draws
 * nothing, the plain modules it reads are the shipped ones, and `bindings` give the stand-ins a
 * test finds by identity.
 */
export const guestPane = (hooks, t, bindings) => {
  const useErrorHandler = bindings?.useErrorHandler ?? (() => ({ notifyError: () => undefined }));
  return make(GUEST_PANE, 'GuestConfiguration', {
    ...withStubs(GUEST_PANE, {}),
    React: { ...React, ...hooks },
    ...hooks,
    useSyncExternalStore: hooks.useSyncExternalStore ?? ((_subscribe, read) => read()),
    useTranslation: () => ({ t }),
    useErrorHandler,
    useSaveFailure: saveFailure(hooks, (...args) => useErrorHandler().notifyError(...args)),
    useReconnectRefetch: () => undefined,
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useAuth: () => ({ authMode: 'authenticated', isAdmin: true }),
    ApiService: {
      getFetchOptions: (options) => ({ ...options }),
      getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) })
    },
    assertOk: async (response) => {
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      return response;
    },
    changeFailure,
    getChangeErrorMessage,
    getErrorMessage,
    isTimeoutError,
    isUnansweredError,
    failedWith,
    PREFILL_SERVICES: prefillServices.PREFILL_SERVICES,
    prefillServiceRecord: prefillServices.prefillServiceRecord,
    TIME_SETTING_VALUES: timezone.TIME_SETTING_VALUES,
    clockFromTimeSetting: pending.clockFromTimeSetting,
    timeSettingFromClock: pending.timeSettingFromClock,
    getPendingValue: pending.getPendingValue,
    setPendingPreference: pending.setPendingPreference,
    dropPendingPreference: pending.dropPendingPreference,
    subscribe: pending.subscribe,
    SAVE_TIMEOUT_MS,
    durationOptions: userTypes.durationOptions,
    refreshRateOptions: userTypes.refreshRateOptions,
    showToast: () => undefined,
    getOnOffOptions: onOff.getOnOffOptions,
    getTimeFormatOptions: timeFormats.getTimeFormatOptions,
    guestTimeFormatKeys: timeFormats.guestTimeFormatKeys,
    toGuestPrefillConfig: guestPrefill.toGuestPrefillConfig,
    getThreadOptions: threads.getThreadOptions,
    MAX_THREAD_VALUE,
    withoutSent: drafts.withoutSent,
    sameStoredValue: preferenceDraftUtils.sameStoredValue,
    ...bindings
  });
};

/**
 * The props of the Guest access pane for the length answer `guestDuration`: nothing locked, no
 * guest signed in, and every change callback done at once.
 */
export const guestProps = (guestDuration) => ({
  guestDuration,
  onDurationChange: async () => undefined,
  guestDefaultsError: null,
  guestDefaultsLoaded: true,
  guestModeLocked: false,
  onToggleGuestLock: async () => undefined,
  guestCount: 0,
  onGuestsChanged: () => undefined,
  defaultGuestTheme: 'dark-default',
  onGuestThemeChange: async () => undefined,
  defaultGuestRefreshRate: 'STANDARD',
  onGuestRefreshRateChange: async () => undefined,
  guestRefreshRateLocked: false,
  onGuestRefreshRateLockChange: async () => undefined,
  availableThemes: []
});

/** The row label key of each default-preference toggle, keyed by the preference it saves. */
const ROW_LABELS = {
  sharpCorners: 'user.guest.preferences.sharpCorners.label',
  disableTooltips: 'activeSessions.preferencesModal.tooltips',
  showDatasourceLabels: 'user.guest.preferences.datasourceLabels.label',
  signIn: 'user.panes.prefs.newGuestsCanSignIn'
};

const ToggleSwitch = stub('ToggleSwitch');
const PaneSettingRow = stub('PaneSettingRow');
const SaveBar = stub('SaveBar');
const Button = stub('Button');
const Alert = stub('Alert');

/**
 * Runs the component on one hook store. Effects are not run: the pane starts with its defaults
 * shown, and nothing here depends on a load. `lockCalls` records each sign-in lock the host stored.
 */
export const mountPane = () => {
  const store = hookStore({ effects: false });
  const lockCalls = [];
  const Pane = guestPane(store.hooks, (key) => key, {
    ToggleSwitch,
    PaneSettingRow,
    SaveBar,
    Button,
    Alert
  });
  const props = {
    ...guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 }),
    onToggleGuestLock: async (locked) => {
      lockCalls.push(locked);
    }
  };

  /** The toggles, the Save button and any save failure as drawn now. */
  const draw = () => {
    const toggles = {};
    let save = null;
    let failure = null;
    const walk = (node, rowLabel) => {
      if (Array.isArray(node)) {
        node.forEach((child) => walk(child, rowLabel));
        return;
      }
      if (!React.isValidElement(node)) return;
      const label = node.type === PaneSettingRow ? node.props.label : rowLabel;
      if (node.type === ToggleSwitch) {
        const key = Object.keys(ROW_LABELS).find((name) => ROW_LABELS[name] === label);
        if (key) toggles[key] = node.props;
      }
      if (node.type === SaveBar && node.props.label === 'common.save') {
        save = node.props;
        // Confirmation dialogs draw their own warning and error alerts, so read the save failure from SaveBar.
        if (
          React.isValidElement(node.props.failure) &&
          node.props.failure.type === Alert &&
          node.props.failure.props.color === 'error'
        ) {
          failure = node.props.failure.props;
        }
      }
      Object.values(node.props).forEach((value) => walk(value, label));
    };
    const tree = store.draw(() => Pane(props));
    walk(tree, null);
    for (const key of Object.keys(ROW_LABELS)) assert.ok(toggles[key], `no ${key} toggle is drawn`);
    assert.ok(save, 'no Save button is drawn');
    return { toggles, save, failure };
  };
  return { draw, lockCalls };
};
