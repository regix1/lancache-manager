import assert from 'node:assert/strict';
import test from 'node:test';
import { abortableHold, mountPanel } from './prefill-panel.mjs';

/**
 * What one Prefill session or sign-in leaves behind: an open confirm dialog closes with its session,
 * a library reload queued before or during a sign-out does not run after it, a background event
 * during a signed-out Rescan does not queue a second reload, and a signed-out Rescan interrupted
 * by a cache clear still ends with its answer.
 */

const activeSession = (id) => ({
  id,
  status: 'Active',
  expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
  loginAttempt: null,
  maxConcurrentRuns: 1
});

/** A stand-in for `fetch` that holds every library request in `held`. */
const holdGames = (held) => (url, options) => {
  if (!String(url).endsWith('/games')) return Promise.resolve({ ok: true, json: async () => ({}) });
  const gate = abortableHold(options?.signal);
  held.push(gate);
  return gate.promise;
};

const failureLines = (panel) =>
  panel.logs.filter((entry) => entry.message === 'prefill.log.failedLoadLibrary').length;

test('a confirm dialog left open when its session ends stays closed on the next session', async () => {
  const panel = await mountPanel({ signalR: { session: activeSession('session-1') } });
  const confirmOpen = () =>
    panel
      .drawn()
      .some((element) => element.type?.name === 'ConfirmationModal' && element.props.opened);
  try {
    panel.propsOf('PrefillCommandButtons').onCommandClick('prefill-all');
    await panel.settle();
    assert.equal(confirmOpen(), true, 'the command did not ask for a confirmation');

    panel.signalR.session = null;
    await panel.settle();
    panel.signalR.session = activeSession('session-2');
    await panel.settle();
    assert.equal(confirmOpen(), false, "the new session opened the old session's dialog");
  } finally {
    panel.unmount();
  }
});

test('a library reload queued before a sign-out does not run after it', async () => {
  const held = [];
  const panel = await mountPanel({
    signalR: { session: activeSession('session-1') },
    fetch: holdGames(held)
  });
  try {
    await panel.broadcast('PrefillCacheChanged');
    await panel.broadcast('PrefillCacheChanged');
    assert.equal(held.length, 1, 'the second broadcast did not wait for the running reload');

    panel.signalR.isLoggedIn = false;
    await panel.settle();
    assert.equal(held.length, 1, 'the signed-out page asked for the library');
    assert.equal(failureLines(panel), 0);
  } finally {
    panel.unmount();
  }
});

test('a cache event right after sign-out while the aborted pass unwinds starts no reload', async () => {
  const held = [];
  const panel = await mountPanel({
    signalR: { session: activeSession('session-1') },
    fetch: (url) => {
      if (!String(url).endsWith('/games')) {
        return Promise.resolve({ ok: true, json: async () => ({}) });
      }
      // Deliberately ignores AbortSignal so reloadGamesOnce stays in its try block across sign-out.
      let release;
      const promise = new Promise((resolve, reject) => {
        release = { resolve, reject };
      });
      held.push(release);
      return promise;
    }
  });
  try {
    await panel.broadcast('PrefillCacheChanged');
    assert.equal(held.length, 1, 'expected one running signed-in reload');

    panel.signalR.isLoggedIn = false;
    await panel.settle();
    await panel.broadcast('PrefillCacheChanged');
    held[0].reject(new Error('Aborted'));
    await panel.settle();

    assert.equal(held.length, 1, 'the signed-out broadcast queued another library reload');
    assert.equal(failureLines(panel), 0);
  } finally {
    panel.unmount();
  }
});

test('a cache event during a signed-out Rescan does not queue a second reload', async () => {
  const held = [];
  let requests = 0;
  const panel = await mountPanel({
    signalR: { session: activeSession('session-1'), isLoggedIn: false },
    fetch: (url, options) => {
      if (!String(url).endsWith('/games')) {
        return Promise.resolve({ ok: true, json: async () => ({}) });
      }
      requests += 1;
      if (requests === 1) {
        const gate = abortableHold(options?.signal);
        held.push(gate);
        return gate.promise;
      }
      return Promise.reject(new Error('Login required'));
    }
  });
  try {
    const rescan = panel.propsOf('GameSelectionModal').onRescan();
    await panel.settle();
    assert.equal(requests, 1, 'expected one running Rescan request');

    await panel.broadcast('PrefillCacheChanged');
    held[0].reject(new Error('Login required'));
    await rescan;
    await panel.settle();

    assert.equal(requests, 1, 'the broadcast queued a second signed-out library request');
    assert.equal(failureLines(panel), 1);
  } finally {
    panel.unmount();
  }
});

test('a signed-out Rescan interrupted by a cache clear still shows its failure', async () => {
  const held = [];
  const panel = await mountPanel({
    signalR: { session: activeSession('session-1'), isLoggedIn: false },
    api: { clearAllPrefillCache: async () => undefined },
    fetch: holdGames(held)
  });
  try {
    const rescan = panel.propsOf('GameSelectionModal').onRescan();
    await panel.settle();
    const clear = panel.propsOf('GameSelectionModal').onClearAllCache();
    await panel.settle();
    assert.equal(held.length, 2, 'the clear dropped the Rescan it interrupted');

    held[1].reject(new Error('Login required'));
    await Promise.all([rescan, clear]);
    await panel.settle();
    const picker = panel.propsOf('GameSelectionModal');
    assert.equal(picker.isLoading, false);
    assert.equal(picker.error, 'Login required');
    assert.equal(failureLines(panel), 1);
  } finally {
    panel.unmount();
  }
});
