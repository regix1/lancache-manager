import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, liftConstArrow, liftHookCallback, make } from './transpile-module.mjs';

/**
 * Saving a setting in CacheSettings or UserTab must retire any older in-flight GET for that
 * setting so a slow GET that answers after the save cannot paint the old value back when SignalR
 * is down. In UserTab, raising the saved field's push counter must leave loadGuestDefaults able to
 * finish loading the other fields and clear loadingGuestDefaults.
 */

const CACHE_SETTINGS = 'src/components/features/management/cache/CacheSettings.tsx';
const USER_TAB = 'src/components/features/user/UserTab.tsx';

test('CacheSettings removal mode and slice size saves retire older in-flight GETs', async () => {
  const { hooks, draw, unmount } = hookStore();
  const handlers = new Map();
  const modeGets = [];
  const sliceGets = [];

  const Card = make(
    CACHE_SETTINGS,
    'CacheSettings',
    withStubs(CACHE_SETTINGS, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({
        isConnected: false,
        on: (event, fn) => handlers.set(event, [...(handlers.get(event) ?? []), fn]),
        off: (event, fn) =>
          handlers.set(
            event,
            (handlers.get(event) ?? []).filter((entry) => entry !== fn)
          )
      }),
      useReconnectRefetch: () => undefined,
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message,
      isUnansweredError: () => false,
      formatBytes: (bytes) => `${bytes} B`,
      ApiService: {
        getCacheRemovalMode: () => {
          const next = deferred();
          modeGets.push(next);
          return next.promise;
        },
        setCacheRemovalMode: async () => undefined,
        getCacheSliceSize: () => {
          const next = deferred();
          sliceGets.push(next);
          return next.promise;
        },
        setCacheSliceSize: async () => undefined
      }
    })
  );

  let tree;
  const render = () => {
    tree = draw(() =>
      Card({ authMode: 'authenticated', mockMode: false, onError: () => undefined })
    );
    return tree;
  };
  const emit = (event) => {
    for (const fn of [...(handlers.get(event) ?? [])]) fn();
  };
  const control = (name) => elementsIn(tree).find((el) => el.type?.name === name);

  try {
    render();
    modeGets[0].resolve('thorough');
    sliceGets[0].resolve(null);
    await turn();
    render();
    assert.equal(control('SegmentedControl').props.value, 'thorough');
    assert.equal(control('EnhancedDropdown').props.value, 'auto');

    // Start an older GET for removal mode that will return 'thorough'.
    emit('CacheRemovalModeChanged');
    assert.equal(modeGets.length, 2);

    // Switch to Fast and confirm while that GET is still in flight (no SignalR event after save).
    await control('SegmentedControl').props.onChange('fast');
    await turn();
    render();
    await control('ConfirmationModal').props.onConfirm();
    await turn();
    render();
    assert.equal(control('SegmentedControl').props.value, 'fast');

    // The older GET now resolves with 'thorough' -> must be ignored.
    modeGets[1].resolve('thorough');
    await turn();
    render();
    assert.equal(
      control('SegmentedControl').props.value,
      'fast',
      'late older GET must not paint thorough over saved fast mode'
    );

    // Repeat switching back to Thorough while an older GET returning 'fast' is in flight.
    emit('CacheRemovalModeChanged');
    assert.equal(modeGets.length, 3);
    await control('SegmentedControl').props.onChange('thorough');
    await turn();
    render();
    assert.equal(control('SegmentedControl').props.value, 'thorough');

    modeGets[2].resolve('fast');
    await turn();
    render();
    assert.equal(
      control('SegmentedControl').props.value,
      'thorough',
      'late older GET must not paint fast over saved thorough mode'
    );

    // Start an older GET for slice size that will return null (auto).
    emit('CacheSliceSizeChanged');
    assert.equal(sliceGets.length, 2);

    // Save a manual slice size while the older GET is still in flight.
    await control('EnhancedDropdown').props.onChange('1048576');
    await turn();
    render();
    assert.equal(control('EnhancedDropdown').props.value, '1048576');

    // The older GET now resolves with null -> must be ignored.
    sliceGets[1].resolve(null);
    await turn();
    render();
    assert.equal(
      control('EnhancedDropdown').props.value,
      '1048576',
      'late older GET must not paint auto over saved slice size'
    );
  } finally {
    unmount();
  }
});

test('UserTab guest-default saves retire only their own field on an in-flight loadGuestDefaults while load still finishes', async () => {
  const state = {
    guestDuration: { durationHours: 6, source: 'ui' },
    guestModeLocked: false,
    defaultGuestTheme: 'dark-default',
    defaultGuestRefreshRate: 'STANDARD',
    guestRefreshRateLocked: false,
    availableThemes: [],
    guestDefaultsError: null,
    guestDefaultsLoaded: false,
    loadingGuestDefaults: false
  };
  const setter = (key) => (next) => {
    state[key] = typeof next === 'function' ? next(state[key]) : next;
  };
  const pendingLoad = deferred();
  const guestDefaultsRequestRef = { current: 0 };
  const guestDefaultPushesRef = {
    current: { duration: 0, guestLock: 0, theme: 0, refreshRate: 0, refreshRateLock: 0 }
  };

  const sharedScope = {
    guestDefaultsRequestRef,
    guestDefaultPushesRef,
    ApiService: {
      getGuestConfig: () => pendingLoad.promise.then(() => ({ isLocked: false })),
      getGuestSessionDuration: () =>
        pendingLoad.promise.then(() => ({ durationHours: 6, source: 'ui' })),
      getGuestThemePreference: () => pendingLoad.promise.then(() => ({ themeId: 'dark-default' })),
      getDefaultGuestRefreshRate: () =>
        pendingLoad.promise.then(() => ({ refreshRate: 'STANDARD', locked: false })),
      setGuestSessionDuration: async (hours) => ({ durationHours: hours, source: 'ui' }),
      setGuestConfigLock: async () => undefined,
      setGuestThemePreference: async () => undefined,
      setDefaultGuestRefreshRate: async () => undefined,
      setGuestRefreshRateLock: async () => undefined
    },
    themeService: {
      loadThemes: () =>
        pendingLoad.promise.then(() => ({
          themes: [{ meta: { id: 'dark-default', name: 'Dark' } }],
          loadError: null
        }))
    },
    setGuestDuration: setter('guestDuration'),
    setGuestModeLocked: setter('guestModeLocked'),
    setDefaultGuestTheme: setter('defaultGuestTheme'),
    setDefaultGuestRefreshRate: setter('defaultGuestRefreshRate'),
    setGuestRefreshRateLocked: setter('guestRefreshRateLocked'),
    setAvailableThemes: setter('availableThemes'),
    setGuestDefaultsError: setter('guestDefaultsError'),
    setGuestDefaultsLoaded: setter('guestDefaultsLoaded'),
    setLoadingGuestDefaults: setter('loadingGuestDefaults'),
    getErrorMessage: (error) => error.message
  };

  const loadGuestDefaults = bindLifted(
    liftHookCallback(USER_TAB, 'useCallback', 'getGuestSessionDuration'),
    sharedScope
  );
  const handleUpdateDuration = bindLifted(
    liftConstArrow(USER_TAB, 'handleUpdateDuration'),
    sharedScope
  );
  const handleToggleGuestLock = bindLifted(
    liftConstArrow(USER_TAB, 'handleToggleGuestLock'),
    sharedScope
  );
  const handleUpdateGuestTheme = bindLifted(
    liftConstArrow(USER_TAB, 'handleUpdateGuestTheme'),
    sharedScope
  );
  const handleUpdateGuestRefreshRate = bindLifted(
    liftConstArrow(USER_TAB, 'handleUpdateGuestRefreshRate'),
    sharedScope
  );
  const handleUpdateGuestRefreshRateLock = bindLifted(
    liftConstArrow(USER_TAB, 'handleUpdateGuestRefreshRateLock'),
    sharedScope
  );

  // Start loadGuestDefaults (reads old values) and hold it open.
  const loadPromise = loadGuestDefaults();
  assert.equal(state.loadingGuestDefaults, true);

  // Save all five guest defaults while that GET is in flight (no SignalR pushes).
  await handleUpdateDuration(24);
  await handleToggleGuestLock(true);
  await handleUpdateGuestTheme('graphite');
  await handleUpdateGuestRefreshRate('FAST');
  await handleUpdateGuestRefreshRateLock(true);

  // Now the older GET completes.
  pendingLoad.resolve();
  await loadPromise;

  assert.deepEqual(state.guestDuration, { durationHours: 24, source: 'ui' });
  assert.equal(state.guestModeLocked, true);
  assert.equal(state.defaultGuestTheme, 'graphite');
  assert.equal(state.defaultGuestRefreshRate, 'FAST');
  assert.equal(state.guestRefreshRateLocked, true);
  assert.equal(state.guestDefaultsLoaded, true, 'loadGuestDefaults must still finish loading');
  assert.equal(state.loadingGuestDefaults, false, 'loadingGuestDefaults must still clear');
});
