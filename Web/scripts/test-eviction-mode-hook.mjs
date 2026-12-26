import assert from 'node:assert/strict';
import test from 'node:test';
import { evictionModeHook, eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { declaredValue } from './transpile-module.mjs';

/**
 * The Dashboard, the Downloads page and the Storage page's eviction card read the evicted-data mode
 * through one hook. The mode reaches it three ways: the settings read, the server's push when any
 * browser saves, and the in-tab event the Storage card raises on its own save. The newest of them
 * wins: a push that lands while a read waits is not undone by that read's older answer, and it ends
 * the read's loading as well, since the dropped read no longer can.
 *
 * The shipped hook runs on the shared hook store with the shipped reconnect hook, a stand-in hub and
 * a stand-in window, each settings read held until the test answers it.
 */

const SETTINGS_CHANGED = declaredValue(
  'src/components/features/management/sections/managementStorageKeys.ts',
  'EVICTION_SETTINGS_CHANGED_EVENT'
);
const PUSH = 'EvictionSettingsChanged';

/**
 * The shipped hook, mounted.
 *
 * @param {{ mockMode?: boolean, isAdmin?: boolean }} [options] Whether the app runs on generated data,
 *   and whether an account reads the page.
 * @returns {object} The hook's `heldPage` (its `reads` are the held settings reads), `shown()`,
 *   which draws it once and returns what it hands the page, the `hub`, `push(mode)` (the server's
 *   push), `saveHere(mode)` (the in-tab event) and `setConnected(up)`.
 */
const mountEvictionMode = ({ mockMode = false, isAdmin = true } = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const window = new EventTarget();
  let page;
  const useEvictionMode = evictionModeHook({
    hooks,
    hub,
    window,
    api: { getEvictionSettings: (...args) => page.held('getEvictionSettings')(...args) },
    mockMode,
    isAdmin
  });
  const shown = () => draw(() => useEvictionMode());
  page = heldPage(shown, unmount);
  return {
    ...page,
    shown,
    hub,
    push: (mode) => hub.deliver(PUSH, { evictedDataMode: mode }),
    saveHere: (mode) =>
      window.dispatchEvent(
        new CustomEvent(SETTINGS_CHANGED, { detail: { evictedDataMode: mode } })
      ),
    setConnected: (up) => {
      hub.isConnected = up;
    }
  };
};

/** The part of the hook's answer a page draws. */
const drawn = ({ mode, loading, error }) => ({ mode, loading, error });

test('the mode is null before the first answer', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    assert.equal(eviction.reads.length, 1, 'the hook sent no settings read');
    assert.deepEqual(drawn(eviction.shown()), { mode: null, loading: true, error: null });
  } finally {
    eviction.unmount();
  }
});

test('a pushed mode stays when an older read answers after it', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    eviction.push('remove');
    await eviction.settle();
    eviction.reads[0].resolve({ evictedDataMode: 'show' });
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), { mode: 'remove', loading: false, error: null });
  } finally {
    eviction.unmount();
  }
});

test('the in-tab save event moves the mode and the request counter at once', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    eviction.reads[0].resolve({ evictedDataMode: 'show' });
    await eviction.settle();
    assert.equal(eviction.shown().mode, 'show');
    const { requestRef } = eviction.shown();
    const before = requestRef.current;
    eviction.saveHere('hide');
    assert.equal(
      requestRef.current,
      before + 1,
      'the event did not move the counter before it returned'
    );
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), { mode: 'hide', loading: false, error: null });
  } finally {
    eviction.unmount();
  }
});

test('a push during a read ends the loading', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    assert.equal(eviction.shown().loading, true, 'the read did not show loading');
    eviction.push('hide');
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), { mode: 'hide', loading: false, error: null });
  } finally {
    eviction.unmount();
  }
});

test('a failed read shows its failure until a reload answers', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    eviction.reads[0].reject(new Error('settings read failed'));
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), {
      mode: null,
      loading: false,
      error: 'settings read failed'
    });
    eviction.shown().reload();
    await eviction.settle();
    assert.equal(eviction.reads.length, 2, 'reload sent no settings read');
    assert.deepEqual(
      drawn(eviction.shown()),
      { mode: null, loading: true, error: 'settings read failed' },
      'the failure left the screen before the new read answered'
    );
    eviction.reads[1].resolve({ evictedDataMode: 'show' });
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), { mode: 'show', loading: false, error: null });
  } finally {
    eviction.unmount();
  }
});

test('a reconnect reads the mode again', async () => {
  const eviction = mountEvictionMode();
  try {
    await eviction.settle();
    eviction.reads[0].resolve({ evictedDataMode: 'show' });
    await eviction.settle();
    eviction.setConnected(false);
    await eviction.settle();
    assert.equal(eviction.reads.length, 1, 'a dropped connection sent a read');
    eviction.setConnected(true);
    await eviction.settle();
    assert.equal(eviction.reads.length, 2, 'the reconnect sent no settings read');
    eviction.reads[1].resolve({ evictedDataMode: 'remove' });
    await eviction.settle();
    assert.deepEqual(drawn(eviction.shown()), { mode: 'remove', loading: false, error: null });
  } finally {
    eviction.unmount();
  }
});

test('mock mode sends no read, leaves the mode null and still follows pushes', async () => {
  const eviction = mountEvictionMode({ mockMode: true });
  try {
    await eviction.settle();
    assert.equal(eviction.reads.length, 0, 'mock mode sent a settings read');
    assert.deepEqual(drawn(eviction.shown()), { mode: null, loading: false, error: null });
    eviction.push('hide');
    await eviction.settle();
    assert.equal(eviction.shown().mode, 'hide', 'mock mode stopped following the push');
  } finally {
    eviction.unmount();
  }
});

test("a guest's page sends no read, also after a reconnect, and still follows pushes", async () => {
  const eviction = mountEvictionMode({ isAdmin: false });
  try {
    await eviction.settle();
    eviction.setConnected(false);
    await eviction.settle();
    eviction.setConnected(true);
    await eviction.settle();
    assert.equal(eviction.reads.length, 0, 'a guest sent a settings read');
    assert.deepEqual(drawn(eviction.shown()), { mode: null, loading: false, error: null });
    eviction.push('hide');
    await eviction.settle();
    assert.equal(eviction.shown().mode, 'hide', 'a guest stopped following the push');
  } finally {
    eviction.unmount();
  }
});
