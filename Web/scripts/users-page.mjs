import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { featureTree, inert } from './component-tree.mjs';
import { compileToUrl, compileTree, moduleUrl } from './transpile-module.mjs';

/**
 * The shipped Users page, drawn with every feature component it draws on one hook store, for a
 * test that steps the sessions list through its load states by hand. The sessions hook returns
 * whatever `sessionsState()` gives at each draw; every server read stays open. An equivalent mount
 * that answers the reads is private to `test-users-page-draws-what-the-server-allows.mjs`.
 */

export const USERS = 'src/components/features/user/UserTab.tsx';

const { DEFAULT_PREFERENCES } = await import(await compileToUrl('../src/types/userPreferences.ts'));
const { PREFILL_SERVICES, prefillServiceRecord } = await import(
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

/** A session row as the sessions list sends it. */
export const sessionRow = (changes) => ({
  accountDeleted: false,
  ipAddress: '192.168.1.20',
  userAgent: null,
  createdAt: '2026-11-15T08:00:00Z',
  lastSeenAt: '2026-11-15T09:00:00Z',
  expiresAt: '2026-11-15T20:00:00Z',
  isExpired: false,
  isRevoked: false,
  isCurrentSession: false,
  isSharedSession: false,
  signedOut: false,
  ...Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionEnabledField, false])),
  ...changes
});

/** This window's own shared session, as the list sends it while sign-in is off. */
export const ownSharedSession = (id) =>
  sessionRow({
    id,
    sessionType: 'admin',
    accountId: null,
    username: null,
    isCurrentSession: true,
    isSharedSession: true
  });

/**
 * Mounts the page for `viewer` on a desktop, with no pick remembered. `sessionsState` returns the
 * sessions hook's state for the next draw; `answers` gives the server reads that answer, by
 * `ApiService` name; `standIns` replace the named components the page draws. The `ui/` stand-ins
 * a test reads by identity are returned with it.
 */
export const mountUsersPage = async ({ viewer, sessionsState, answers = {}, standIns = {} }) => {
  const { hooks, draw } = hookStore();
  const never = () => new Promise(() => undefined);
  const api = new Proxy(answers, { get: (target, key) => (key in target ? target[key] : never) });
  globalThis.fetch = never;
  const ListRow = inert('ListRow');
  const ErrorBlock = inert('ErrorBlock');
  const CustomScrollbar = inert('CustomScrollbar');
  const SegmentedControl = inert('SegmentedControl');
  const tree = await featureTree(USERS, 'UserTab', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useAuth: () => viewer,
    useIsDesktop: () => true,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useReconnectRefetch: () => undefined,
    useHeldValue: (value) => value,
    useCopyFeedback: () => [false, () => undefined],
    useFormattedDateTime: (value) => String(value ?? ''),
    useRefreshRate: () => ({
      systemRate: 'STANDARD',
      refreshRate: 'STANDARD',
      isControlledByAdmin: false
    }),
    useDefaultGuestPreferences: () => ({ prefs: { allowedTimeFormats: [] }, loading: false }),
    useSessionPreferences: () => ({
      getSessionPreferences: () => null,
      loadSessionPreferences: async () => undefined,
      isLoaded: () => false,
      isLoading: () => true
    }),
    useUserSessions: () => ({
      historySessions: [],
      reload: async () => undefined,
      getSessionStatus: () => 'active',
      ...sessionsState()
    }),
    useUserAccounts: () => ({
      accounts: [],
      loading: false,
      loadError: null,
      loaded: true,
      reload: async () => undefined,
      saveAccount: async () => undefined,
      deleteAccount: async () => undefined,
      setAccountDisabled: async () => undefined,
      disablingAccountId: null
    }),
    useGuestThreadDefaults: () => ({
      values: prefillServiceRecord(() => null),
      error: null,
      retrying: false,
      retry: async () => undefined
    }),
    storage: {
      getJSON: () => null,
      setJSON: () => undefined,
      removeItem: () => undefined,
      getItem: () => null,
      setItem: () => undefined
    },
    ApiService: api,
    themeService: { loadThemes: never },
    getErrorMessage: (error) => error.message,
    isAbortError: () => false,
    useReaderClock: () => ({}),
    formatTimestamp: (value) => String(value ?? ''),
    authService: { authMode: 'authenticated' },
    assertOk: async () => undefined,
    isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
    copyText: async () => true,
    DEFAULT_PREFERENCES,
    PREFILL_SERVICES,
    prefillServiceRecord,
    ListRow,
    ErrorBlock,
    CustomScrollbar,
    SegmentedControl,
    ...standIns
  });
  const view = () => draw(() => tree.draw(tree.Root({})));
  const settle = async () => {
    for (let step = 0; step < 12; step += 1) {
      await turn();
      view();
    }
  };
  return { view, settle, ListRow, ErrorBlock, CustomScrollbar, SegmentedControl };
};
