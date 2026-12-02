import React from 'react';
import { withStubs } from './component-tree.mjs';
import { failedWith } from './failure-attempt.mjs';
import { compileTree, make, moduleUrl } from './transpile-module.mjs';

const GUEST_PANE = 'src/components/features/user/GuestConfiguration.tsx';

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
export const guestPane = (hooks, t, bindings) =>
  make(GUEST_PANE, 'GuestConfiguration', {
    ...withStubs(GUEST_PANE, {}),
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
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
    getErrorMessage: (error) => String(error),
    failedWith,
    PREFILL_SERVICES: prefillServices.PREFILL_SERVICES,
    prefillServiceRecord: prefillServices.prefillServiceRecord,
    TIME_SETTING_VALUES: timezone.TIME_SETTING_VALUES,
    clockFromTimeSetting: pending.clockFromTimeSetting,
    timeSettingFromClock: pending.timeSettingFromClock,
    durationOptions: userTypes.durationOptions,
    refreshRateOptions: userTypes.refreshRateOptions,
    showToast: () => undefined,
    getOnOffOptions: onOff.getOnOffOptions,
    getTimeFormatOptions: timeFormats.getTimeFormatOptions,
    guestTimeFormatKeys: timeFormats.guestTimeFormatKeys,
    toGuestPrefillConfig: guestPrefill.toGuestPrefillConfig,
    getThreadOptions: threads.getThreadOptions,
    withoutSent: drafts.withoutSent,
    sameStoredValue: preferenceDraftUtils.sameStoredValue,
    ...bindings
  });

/**
 * The props of the Guest access pane for the length answer `guestDuration`: nothing locked, no
 * guest signed in, and every change callback done at once.
 */
export const guestProps = (guestDuration) => ({
  guestDuration,
  onDurationChange: async () => undefined,
  guestDefaultsError: null,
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
