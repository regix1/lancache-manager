import assert from 'node:assert/strict';
import { mock, test } from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { abortableHold, cachedOnCard, commandCard, mountPanel } from './prefill-panel.mjs';
import { bindLifted, compileToUrl, liftHookCallback } from './transpile-module.mjs';

/**
 * A game that finishes in any container changes the cached list this page shares. The page reads its
 * size estimate again then, and the size on screen and "Start download" stay as they are until the
 * new size lands. The card counts the same cached games as the picker, also when the picker closes
 * while the list is read again.
 */

const { resolveCacheStatus } = await import(
  await compileToUrl('../src/components/features/prefill/cachedApps.ts')
);
const GAMES = ['1', '2', '3'].map((appId) => ({ appId, name: `Game ${appId}` }));

const mountGames = (invoke, api = {}) =>
  mountPanel({
    signalR: {
      session: {
        id: 'session-1',
        status: 'Active',
        expiresAt: '2999-01-01T00:00:00Z',
        loginAttempt: null,
        maxConcurrentRuns: 1
      },
      hubConnection: { current: { state: 'Connected', invoke } }
    },
    api: {
      getPrefillCachedApps: async () => GAMES.map(({ appId }) => ({ appId })),
      getPrefillCacheStatus: async () => ({
        upToDateAppIds: ['1'],
        outdatedAppIds: ['2'],
        unknownAppIds: ['3'],
        message: null
      }),
      ...api
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? GAMES : {})
    })
  });

test('a cache change keeps the size and Start download until the new size lands', async () => {
  let answer = Promise.resolve(5000);
  let reads = 0;
  mock.timers.enable({ apis: ['setTimeout'] });
  const page = await mountGames(async (method) => {
    if (method !== 'GetSelectedAppsStatusAsync') return undefined;
    reads += 1;
    const totalDownloadSize = await answer;
    return {
      totalDownloadSize,
      apps: [{ ...GAMES[0], downloadSize: totalDownloadSize, isUpToDate: false }]
    };
  });
  const shown = () => ({
    size: page.propsOf('PrefillCommandButtons').estimatedSize.bytes,
    loading: page.propsOf('PrefillCommandButtons').estimatedSize.loading,
    startOff: page.propsOf('ConfirmationModal').confirmDisabled
  });
  const wait = async () => {
    mock.timers.tick(500);
    await page.settle();
  };
  try {
    await page.propsOf('GameSelectionModal').onSave(['1']);
    await page.settle();
    await wait();
    page.propsOf('PrefillCommandButtons').onCommandClick('prefill');
    await page.settle();
    const before = { size: 5000, loading: false, startOff: false };
    assert.deepEqual(shown(), before);

    const held = deferred();
    answer = held.promise;
    await page.broadcast('PrefillCacheChanged');
    assert.deepEqual(shown(), before, 'the event cleared the size before the read began');
    await wait();
    assert.equal(reads, 2, 'the event read no new size');
    assert.deepEqual(shown(), before, 'the size went away while the new one was read');
    held.resolve(700);
    await page.settle();
    assert.deepEqual(shown(), { size: 700, loading: false, startOff: false });

    await page.propsOf('GameSelectionModal').onSave(['1', '2']);
    await page.settle();
    assert.equal(shown().loading, true, 'a new pick kept the size of the old one');
  } finally {
    page.unmount();
    mock.timers.reset();
  }
});

test('the card counts a newly cached game when the picker closes while the list is read', async () => {
  let cached = ['1'];
  let slow = false;
  let reads = 0;
  const page = await mountGames(async () => undefined, {
    getPrefillCachedApps: async (_service, signal) => {
      reads += 1;
      if (slow) await abortableHold(signal).promise;
      return cached.map((appId) => ({ appId }));
    },
    getPrefillCacheStatus: async (_session, appIds) => ({
      upToDateAppIds: appIds,
      outdatedAppIds: [],
      unknownAppIds: [],
      message: null
    })
  });
  try {
    page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await page.settle();
    await page.propsOf('GameSelectionModal').onSave(['1', '2']);
    await page.settle();
    page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await page.settle();
    assert.equal(cachedOnCard(page), 1);

    cached = ['1', '2'];
    slow = true;
    const before = reads;
    await page.broadcast('PrefillCacheChanged');
    assert.equal(reads, before + 1, 'the event read no new list');
    slow = false;
    page.propsOf('GameSelectionModal').onClose();
    await page.settle();
    assert.equal(cachedOnCard(page), 2, 'the card kept the count from before the event');
    assert.equal(reads, before + 2);
  } finally {
    page.unmount();
  }
});

test('the card and the picker count the same cached games of a selection', async () => {
  const page = await mountGames(async () => undefined);
  try {
    page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await page.settle();
    await page.propsOf('GameSelectionModal').onSave(['1', '2', '3']);
    await page.settle();
    const picker = page.propsOf('GameSelectionModal');
    const inPicker = bindLifted(
      liftHookCallback(
        'src/components/features/prefill/GameSelectionModal.tsx',
        'useMemo',
        'selectedInLibrary.filter('
      ),
      {
        selectedInLibrary: picker.selectedAppIds,
        cachedAppIdsSet: new Set(picker.cachedAppIds),
        outdatedAppIdsSet: new Set(picker.outdatedAppIds),
        unknownAppIdsSet: new Set(picker.unknownAppIds),
        resolveCacheStatus
      }
    )();
    assert.equal(inPicker, 1);
    assert.deepEqual(picker.cachedAppIds, ['1', '2', '3'], 'the picker lost a cached record');
    const card = commandCard(page.propsOf('PrefillCommandButtons')).replaceAll('&quot;', '"');
    assert.ok(
      card.includes(`prefill.commands.cachedSelectedLabel {"count":${inPicker}}`),
      `the picker counts ${inPicker} cached game, and the card reads: ${card}`
    );
  } finally {
    page.unmount();
  }
});
