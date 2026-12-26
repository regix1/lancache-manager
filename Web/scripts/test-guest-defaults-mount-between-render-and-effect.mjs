import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { declaredValue, make, ordersOf } from './transpile-module.mjs';

/**
 * When a `useDefaultGuestPreferences` instance renders while `loaded` is still false and the shared
 * fetch settles either before or after that instance's passive `useEffect` subscribes, the instance
 * must sync `prefs` to the loaded defaults and clear `loading` to `false`.
 */

const HOOK = 'src/hooks/useDefaultGuestPreferences.ts';

const createGuestPrefsModule = () => {
  const env = {
    hooks: null,
    reads: []
  };
  const forward =
    (name) =>
    (...args) =>
      env.hooks[name](...args);
  const mod = make(HOOK, '{ useDefaultGuestPreferences }', {
    useState: forward('useState'),
    useEffect: forward('useEffect'),
    useCallback: forward('useCallback'),
    useRef: forward('useRef'),
    useMemo: forward('useMemo'),
    ApiService: { getFetchOptions: () => ({}) },
    assertOk: async (response) => {
      if (!response.ok) throw new Error('read refused');
    },
    getErrorMessage: (error) => error.message,
    useAuth: () => ({ hasSession: true, isLoading: false }),
    useSignalR: () => ({ isConnected: true, connectionId: 'conn-1' }),
    useReconnectRefetch: () => undefined,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    TIME_SETTING_VALUES: declaredValue(
      'src/contexts/TimezoneContext.types.ts',
      'TIME_SETTING_VALUES'
    ),
    CLOCK_KEYS: declaredValue('src/types/userPreferences.ts', 'CLOCK_KEYS'),
    fetch: () =>
      new Promise((resolve) => {
        env.reads.push((body) => resolve({ ok: true, json: async () => body }));
      })
  });
  return { env, mod };
};

test('an instance whose render precedes or follows the shared read settling syncs prefs and clears loading in both orders', async () => {
  const wrong = [];

  for (const order of ordersOf(['settleSharedRead', 'runSecondEffect'])) {
    const { env, mod } = createGuestPrefsModule();
    const firstStore = hookStore();
    const readFirst = () => {
      env.hooks = firstStore.hooks;
      const result = firstStore.draw(() => mod.useDefaultGuestPreferences());
      env.hooks = null;
      return result;
    };

    // First instance mounts and starts the shared fetch.
    readFirst();
    await turns(3);
    assert.equal(env.reads.length, 1, 'shared guest preferences fetch started');

    // Second instance runs its render phase while `loaded === false`, holding back its passive
    // `useEffect` until `runSecondEffect` so we can interleave the shared fetch completion between
    // render and passive effect Commit, or after passive effect Commit.
    const secondStore = hookStore();
    let heldSecondEffects = [];
    let deferSecondEffect = true;
    const secondHooks = {
      ...secondStore.hooks,
      useEffect: (effect, deps) => {
        if (deferSecondEffect) {
          secondStore.hooks.useEffect(() => {
            let cleanup;
            heldSecondEffects.push(() => {
              cleanup = effect();
            });
            return () => {
              if (typeof cleanup === 'function') cleanup();
            };
          }, deps);
        } else {
          secondStore.hooks.useEffect(effect, deps);
        }
      }
    };
    const drawSecond = () => {
      env.hooks = secondHooks;
      const output = secondStore.draw(() => mod.useDefaultGuestPreferences());
      env.hooks = null;
      return output;
    };

    // Render second instance while `loaded` is still false (`prefs` initializes to default, `loading` to true).
    const initialSecond = drawSecond();
    assert.equal(initialSecond.loading, true);
    assert.equal(initialSecond.prefs.showClientNicknames, false);
    deferSecondEffect = false;

    for (const step of order) {
      if (step === 'settleSharedRead') {
        env.reads[0]({
          useLocalTimezone: false,
          useUtcTimezone: false,
          use24HourFormat: true,
          sharpCorners: true,
          disableTooltips: false,
          showDatasourceLabels: true,
          showClientNicknames: true,
          allowedTimeFormats: ['utc']
        });
        await turns(6);
      } else {
        for (const runHeld of heldSecondEffects.splice(0)) runHeld();
        await turns(6);
      }
    }

    const settledSecond = drawSecond();
    firstStore.unmount();
    secondStore.unmount();

    if (
      settledSecond.loading !== false ||
      settledSecond.prefs.showClientNicknames !== true ||
      settledSecond.prefs.sharpCorners !== true
    ) {
      wrong.push(
        `${order.join(' -> ')}: loading=${settledSecond.loading}, showClientNicknames=${settledSecond.prefs.showClientNicknames}, sharpCorners=${settledSecond.prefs.sharpCorners}`
      );
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `a hook instance whose shared read settled between render and passive useEffect stayed unsynced: ${wrong.join('; ')}`
  );
});
