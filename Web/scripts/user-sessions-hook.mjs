import assert from 'node:assert/strict';
import { eventHub, hookStore, turn } from './component-hooks.mjs';
import { compileTree, make, moduleUrl } from './transpile-module.mjs';

/**
 * The Users page's sessions hook on its own store, for a test that holds each list read until it
 * answers it.
 */

const HOOK = 'src/components/features/user/useUserSessions.ts';

/** The compiled shipped service table, for a module that imports it. */
export const prefillServiceConfigUrl = await compileTree(
  '../src/components/features/prefill/hooks/prefillServiceConfig.ts',
  Object.fromEntries(
    ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
      `@components/ui/${name}`,
      moduleUrl(`export const ${name} = () => null;`)
    ])
  )
);
export const { prefillServiceConfig } = await import(prefillServiceConfigUrl);

/**
 * The hook on its own store, each list read held until the test answers it. `useAuth` is the
 * sign-in state the hook reads at each draw; a signed-in admin unless given.
 */
export const mountSessions = ({
  useAuth = () => ({
    accountId: 'admin',
    sessionId: 'admin-session',
    authenticationEnabled: true
  })
} = {}) => {
  // The rows the server holds; a read answers with the rows held when it left.
  const server = { sessions: [] };
  const reads = [];
  const hub = eventHub();
  let reconnect = null;
  const { hooks, draw, unmount } = hookStore();
  const useManagerLoading = make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks);
  const useUserSessions = make(HOOK, 'useUserSessions', {
    ...hooks,
    ApiService: {
      getSessions: () => {
        const answer = {
          sessions: server.sessions.map((row) => ({ ...row })),
          historySessions: [],
          pagination: { totalPages: 1 }
        };
        const { promise, resolve } = Promise.withResolvers();
        reads.push(() => resolve(answer));
        return promise;
      }
    },
    useAuth,
    useMockMode: () => ({ mockMode: false }),
    useSignalR: () => hub,
    failedResetIncludes: () => false,
    useActivityStatus: () => ({ isActiveOrFallback: () => true }),
    useUserPresence: () => ({ isActive: false }),
    useReconnectRefetch: (_isConnected, refetch) => {
      reconnect = refetch;
    },
    useManagerLoading,
    getErrorMessage: (error) => error.message,
    parseUtcDate: (value) => new Date(value),
    prefillServiceConfig,
    // The presence tick runs every 15 seconds; no case here waits for it.
    setInterval: () => 0,
    clearInterval: () => undefined
  });
  const shown = () => draw(() => useUserSessions());
  const settle = async () => {
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      shown();
    }
  };
  /** Answers every read that is out, oldest first, each settled before the next. */
  const answerAll = async () => {
    while (reads.length > 0) {
      reads.shift()();
      await settle();
    }
  };
  /** A loaded list, then a reconnect read held while it is out. */
  const loadedThenReading = async (rows) => {
    server.sessions = rows;
    shown();
    await settle();
    await answerAll();
    reconnect();
    await settle();
    assert.equal(reads.length, 1, 'the reconnect did not read the list');
  };
  return { server, reads, shown, settle, answerAll, loadedThenReading, hub, unmount };
};
