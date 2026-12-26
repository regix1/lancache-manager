import assert from 'node:assert/strict';
import React from 'react';
import { eventHub, heldPage, hookStore, saveFailure, turn } from './component-hooks.mjs';
import { featureTree, inert, withStubs } from './component-tree.mjs';
import { changeFailure, isUnansweredError } from './failure-attempt.mjs';
import { answerAll, send } from './grafana-card.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { compileToUrl, compileTree, make, moduleUrl } from './transpile-module.mjs';

/**
 * The shipped Users page, drawn with every feature component it draws on one hook store, for a
 * test that steps the sessions list through its load states by hand. The sessions hook returns
 * whatever `sessionsState()` gives at each draw; every server read stays open. An equivalent mount
 * that answers the reads is private to `test-users-page-draws-what-the-server-allows.mjs`.
 */

export const USERS = 'src/components/features/user/UserTab.tsx';
const SIGN_IN_PANE = 'src/components/features/user/SignInPane.tsx';

const { DEFAULT_PREFERENCES } = await import(await compileToUrl('../src/types/userPreferences.ts'));
const { getChangeErrorMessage } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);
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
    useSaveFailure: saveFailure(hooks),
    useReconnectRefetch: () => undefined,
    useHeldValue: (value) => value,
    AccountDialogs: inert('AccountDialogs'),
    useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', hooks),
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
    SAVE_TIMEOUT_MS: 30000,
    themeService: { loadThemes: never },
    changeFailure,
    getChangeErrorMessage,
    getErrorMessage: (error) => error.message,
    isAbortError: () => false,
    isTimeoutError: (await shippedUtils(SIGN_IN_PANE))('isTimeoutError'),
    isUnansweredError,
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

/*
 * The Users page's accounts hook on its own, on a server whose list reads and writes are held.
 * Moved from `test-save-outlives-read-already-out.mjs`; `openUsersPage` gained `socket` and
 * `scheduleReload`, and its writes are listed as `ACCOUNT_WRITES`.
 */

const ACCOUNTS = 'src/components/features/user/useUserAccounts.ts';

export const account = (id, username) => ({
  id,
  username,
  role: 'user',
  isMainAdmin: false,
  isDisabled: false,
  createdAtUtc: '2026-12-01T10:00:00Z'
});
const ALICE = account('account-alice', 'alice');
const BOB = account('account-bob', 'bob');
export const rowsOf = (accounts) =>
  accounts.map((row) => `${row.username}${row.isDisabled ? ' (disabled)' : ''}`);

/**
 * The Users page's accounts hook on a server whose list reads and writes are held.
 *
 * @param {object} [socket] The live connection the hook subscribes on; by default it is down, so
 *   no AccountsChanged reaches the page.
 * @param {(fire: () => void) => void} [scheduleReload] What the hook's reload debounce does with
 *   the reload it is handed; by default it drops it.
 * @param {boolean} [firstReadAnswered] False leaves the page's first list read held, so the case
 *   starts while the list has not loaded yet.
 */
export const openUsersPage = async (
  socket = { ...eventHub(), isConnected: false },
  scheduleReload = () => undefined,
  firstReadAnswered = true
) => {
  const server = { accounts: [ALICE, BOB] };
  const { hooks, draw, unmount } = hookStore();
  let page = null;
  globalThis.fetch = (url, options = {}) =>
    send(
      page,
      `${options.method ?? 'GET'} ${url}`,
      () => structuredClone(server.accounts),
      options
    );
  const useUserAccounts = make(
    ACCOUNTS,
    'useUserAccounts',
    withStubs(ACCOUNTS, {
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useMockMode: () => ({ mockMode: false }),
      useSignalR: () => socket,
      useReconnectRefetch: () => undefined,
      useTimeoutCallback: () => scheduleReload,
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      ApiService: {
        getFetchOptions: (options = {}) => options,
        getJsonFetchOptions: (body, options = {}) => ({ ...options, body }),
        handleResponse: async (response) => response
      },
      getChangeErrorMessage,
      getErrorMessage: (error) => error.message,
      SAVE_TIMEOUT_MS: 30000,
      assertOkOrGone: async () => undefined,
      API_BASE: '/api'
    })
  );
  page = heldPage(() => draw(() => useUserAccounts()), unmount);
  const reads = ['GET /api/accounts'];
  // The page's first read answers before the case starts, unless the case holds it.
  page.drawOnce();
  await page.settle();
  if (firstReadAnswered) {
    await answerAll(
      page,
      reads,
      () => undefined,
      (body) => body
    );
    assert.deepEqual(rowsOf(page.drawOnce().accounts), rowsOf(server.accounts), 'list not loaded');
  }
  return {
    server,
    page,
    reads,
    reply: (body) => body,
    // A Retry click reads the list again.
    sendRead: () => page.drawOnce().reload(),
    shown: () => rowsOf(page.drawOnce().accounts),
    held: () => rowsOf(server.accounts)
  };
};

/** Each write on the Users page: what the admin does, the request it sends and what it stores. */
export const ACCOUNT_WRITES = [
  {
    name: 'Users page edit',
    api: `PUT /api/accounts/${ALICE.id}`,
    save: (hook) =>
      hook.saveAccount({ account: ALICE, username: 'alice-renamed', password: '' }, []),
    store: (server) => {
      const saved = { ...ALICE, username: 'alice-renamed' };
      server.accounts = server.accounts.map((row) => (row.id === saved.id ? saved : row));
      return saved;
    }
  },
  {
    name: 'Users page create',
    api: 'POST /api/accounts',
    save: (hook) => hook.saveAccount({ account: null, username: 'carol', password: 'secret' }, []),
    store: (server) => {
      const saved = account('account-carol', 'carol');
      server.accounts = [...server.accounts, saved];
      return saved;
    }
  },
  {
    name: 'Users page disable',
    api: `PUT /api/accounts/${BOB.id}/disabled`,
    save: (hook) => hook.setAccountDisabled(BOB, true),
    store: (server) => {
      const saved = { ...BOB, isDisabled: true };
      server.accounts = server.accounts.map((row) => (row.id === saved.id ? saved : row));
      return saved;
    }
  },
  {
    name: 'Users page delete',
    api: `DELETE /api/accounts/${BOB.id}`,
    save: (hook) => hook.deleteAccount(BOB),
    store: (server) => {
      server.accounts = server.accounts.filter((row) => row.id !== BOB.id);
      return { message: 'deleted' };
    }
  }
];
