import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, compileToUrl, liftHookCallback } from './transpile-module.mjs';

const modalPath =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx';

const { resolveCachedAppIds } = await import(
  await compileToUrl('../src/components/features/prefill/cachedApps.ts')
);
const { completeCacheApps, groupCacheApps, markCacheAppsUnknown } = await import(
  await compileToUrl('../src/components/features/prefill/cacheStatus.ts')
);

const loadSource = liftHookCallback(
  modalPath,
  'useCallback',
  'const key = `${serviceKey}:${sessionId}`'
);
const authEffectSource = liftHookCallback(modalPath, 'useEffect', 'const authenticated =');

test('logout while the scheduled game picker waits on its first load closes the picker instead of showing an empty library', async () => {
  for (const containerUpdate of [
    { label: 'signed-out', isRunning: true, isAuthenticated: false },
    { label: 'stopped', isRunning: false, isAuthenticated: true }
  ]) {
    let selection = {
      serviceKey: 'steam',
      scheduleId: 'schedule-1',
      sessionId: 's1',
      games: [],
      cachedAppIds: [],
      outdatedAppIds: [],
      unknownAppIds: [],
      apps: [],
      message: null
    };
    let loading = null;
    let loaded = false;
    let loadError = null;
    const entered = deferred();
    const requestGate = deferred();
    const gameSelectionRef = { current: selection };
    const gameRequestRef = { current: null };
    const gameAuthRef = { current: { key: 'steam:s1', authenticated: true } };
    const containerRef = {
      current: {
        sessionId: 's1',
        isRunning: true,
        isAuthenticated: true,
        needsRelogin: false
      }
    };

    const setGameSelection = (update) => {
      selection = typeof update === 'function' ? update(selection) : update;
      gameSelectionRef.current = selection;
    };
    const setLoadingGameSelectionService = (value) => {
      loading = value;
    };
    const setGameLoaded = (value) => {
      loaded = value;
    };

    const load = bindLifted(loadSource, {
      current: { current: { opening: 'opening-1' } },
      identityRef: { current: 'account-a' },
      containerRef,
      gameAuthRef,
      gameSelectionRef,
      configRef: { current: { operatingSystems: ['Windows'] } },
      gameRequestRef,
      setLoadingGameSelectionService,
      setGameLoadError: (value) => {
        loadError = value;
      },
      setGameLoaded,
      setGameSelection,
      isScheduledPrefillAnonymousService: () => false,
      getPersistentServiceId: (service) => service,
      t: (key) => key,
      ApiError: Error,
      resolveCachedAppIds,
      completeCacheApps,
      groupCacheApps,
      markCacheAppsUnknown,
      ApiService: {
        getPersistentPrefillGames: (_service, signal) => {
          entered.resolve();
          const abort = () => requestGate.reject(new DOMException('aborted', 'AbortError'));
          if (signal?.aborted) abort();
          else signal?.addEventListener('abort', abort, { once: true });
          return requestGate.promise;
        }
      }
    });

    const pending = load('steam', 's1');
    await entered.promise;

    const controller = gameRequestRef.current.controller;
    assert.equal(loading, 'steam', `${containerUpdate.label}: picker should be loading`);
    assert.equal(controller.signal.aborted, false);

    const nextContainer = {
      sessionId: 's1',
      isRunning: containerUpdate.isRunning,
      isAuthenticated: containerUpdate.isAuthenticated,
      needsRelogin: false
    };
    containerRef.current = nextContainer;

    bindLifted(authEffectSource, {
      target: { serviceKey: 'steam', scheduleId: 'schedule-1' },
      container: nextContainer,
      gameSelection: selection,
      gameAuthRef,
      gameRequestRef,
      gameSelectionRef,
      setGameSelection,
      setLoadingGameSelectionService,
      setGameLoaded,
      loadGameSelection: load,
      isScheduledPrefillAnonymousService: () => false,
      markCacheAppsUnknown
    })();

    await pending;

    assert.equal(controller.signal.aborted, true, `${containerUpdate.label}: load must abort`);
    assert.equal(
      selection,
      null,
      `${containerUpdate.label}: logout during first load must close the scheduled picker instead of leaving an open empty library`
    );
    assert.equal(gameSelectionRef.current, null, `${containerUpdate.label}: selection ref cleared`);
    assert.equal(gameAuthRef.current, null, `${containerUpdate.label}: auth ref cleared`);
    assert.equal(loading, null, `${containerUpdate.label}: loading state cleared`);
    assert.equal(loaded, false, `${containerUpdate.label}: loaded state stays false`);
    assert.equal(loadError, null, `${containerUpdate.label}: aborted load must not set loadError`);
  }
});
