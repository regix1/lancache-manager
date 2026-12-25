import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, heldPage, hookStore, turn } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { abortableHold, mountPanel, t } from './prefill-panel.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';
import { make, operationBusyFor } from './transpile-module.mjs';

/**
 * Retiring an in-flight read or clear must leave no busy state behind and must not present an
 * unloaded row as having no details:
 * - CorruptionManager: a scan start that retires an unloaded details read clears its loading set
 *   and collapses that row so re-expanding fetches fresh details, while keeping rows with loaded
 *   details expanded.
 * - PrefillPanel: switching sessions during "Clear all cached" clears the busy flag without
 *   letting the retired clear clobber a newer clear on the new session.
 * - ScheduledPrefillConfigModal: changing identity while loading games aborts the request and
 *   clears both loadingGameSelectionService and gameLoaded.
 */

const MODAL_FILE =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx';

const DETAIL_ROWS = [{ url: '/depot/1/chunk/a', missCount: 3 }];

const QUEUED_SCAN = {
  id: 'scan',
  type: 'corruption_detection',
  status: 'queued',
  details: { operationId: 'scan', detectionMethod: 'repeated_miss' }
};

test('CorruptionManager collapses an unloaded row when a scan start retires its details read, and re-expanding loads it', async () => {
  const expanderFor = (tree, service) =>
    tree.find(
      (element) =>
        element.props?.['aria-expanded'] !== undefined &&
        [
          t('management.corruption.expandDetails', { service }),
          t('management.corruption.collapseDetails', { service })
        ].includes(element.props['aria-label'])
    );
  for (const outcome of ['accepted', 'refused']) {
    const { hooks, draw, unmount } = hookStore();
    const hub = eventHub();
    const noop = () => undefined;
    let runs = [];
    let page;
    const Manager = corruptionManagerOn(hooks, heldTimers(), {
      API_BASE: '/api',
      fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
      useSignalR: () => hub,
      useNotifications: () => ({ runs, addNotification: noop, isAnyRemovalRunning: false }),
      useOperationBusy: (options) => operationBusyFor(options, runs),
      useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
      ApiService: {
        getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
        getCorruptionDetails: (...args) => page.held('details')(...args),
        startCorruptionDetection: async () => {
          if (outcome === 'refused') throw new Error('scan refused');
          return { status: 'running' };
        },
        getFetchOptions: (options) => options ?? {}
      }
    });
    page = heldPage(
      () => draw(() => Manager({ authMode: 'authenticated', mockMode: false })),
      unmount
    );
    const shown = () => elementsIn(page.drawOnce(), () => undefined);
    const heldOf = (api) => page.reads.filter((read) => read.api === api);

    try {
      await page.settle();
      await page.answer(heldOf('cached'), cachedCorruptionScan);

      expanderFor(shown(), 'steam').props.onClick();
      await page.settle();
      assert.equal(heldOf('details').length, 1, `${outcome}: opening steam sent no details read`);

      hub.deliver('DatabaseResetProgress', { status: 'completed' });
      await page.settle();
      assert.equal(heldOf('cached').length, 1, `${outcome}: reset sent no saved-scan read`);

      const scanAction = shown().find(
        (element) =>
          element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
      );
      scanAction.props.onClick();
      await page.settle();

      if (outcome === 'accepted') {
        await page.answer(heldOf('cached'), cachedCorruptionScan);
        await page.answer(heldOf('details'), DETAIL_ROWS);
        runs = [QUEUED_SCAN];
        await page.settle();
      } else {
        // Retire the pre-click read and fail the replacement read so the saved rows stay on screen.
        const [preClickRead, replacementRead] = heldOf('cached');
        assert.ok(preClickRead && replacementRead, 'refused: expected pre-click and reload reads');
        preClickRead.resolve(cachedCorruptionScan);
        replacementRead.reject(new Error('reload failed'));
        await page.answer(heldOf('details'), DETAIL_ROWS);
        await page.settle();
      }

      const afterTree = shown();
      const expander = expanderFor(afterTree, 'steam');
      assert.ok(expander, `${outcome}: steam row was not drawn`);
      assert.equal(
        expander.props['aria-expanded'],
        false,
        `${outcome}: unloaded steam row stayed expanded after its details read was retired`
      );
      assert.equal(
        afterTree.some(
          (element) => element.type?.name === 'CollapsibleRegion' && element.props.open === true
        ),
        false,
        `${outcome}: retired unloaded row left CollapsibleRegion open (would show noDetailsAvailable)`
      );
      assert.equal(
        afterTree.some(
          (element) =>
            element.type?.name === 'LoadingState' &&
            element.props.message === 'management.corruption.loadingDetails'
        ),
        false,
        `${outcome}: retired details read left loadingDetails spinner drawn`
      );
      assert.equal(
        afterTree.some(
          (element) =>
            element.type?.name === 'DisabledActionGate' &&
            element.props.reason === 'management.corruption.loadingDetails'
        ),
        false,
        `${outcome}: Remove gate still reports loadingDetails after retirement`
      );

      // Re-expanding now starts a fresh details read and shows the rows once it answers.
      expander.props.onClick();
      await page.settle();
      assert.equal(
        heldOf('details').length,
        1,
        `${outcome}: re-expanding steam did not start a fresh details read`
      );
      await page.answer(heldOf('details'), DETAIL_ROWS);
      const reloadedTree = shown();
      assert.deepEqual(
        reloadedTree.find((element) => element.type?.name === 'CorruptionChunkList')?.props.chunks,
        DETAIL_ROWS,
        `${outcome}: fresh details read did not render chunk rows`
      );
    } finally {
      page.unmount();
    }
  }
});

test('CorruptionManager keeps a row with loaded details open when a scan start bumps the result counter', async () => {
  const expanderFor = (tree, service) =>
    tree.find(
      (element) =>
        element.props?.['aria-expanded'] !== undefined &&
        [
          t('management.corruption.expandDetails', { service }),
          t('management.corruption.collapseDetails', { service })
        ].includes(element.props['aria-label'])
    );
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const noop = () => undefined;
  let runs = [];
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    useNotifications: () => ({ runs, addNotification: noop, isAnyRemovalRunning: false }),
    useOperationBusy: (options) => operationBusyFor(options, runs),
    useCacheScanBlocked: () => ({ available: true, tooltip: '' }),
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      getCorruptionDetails: (...args) => page.held('details')(...args),
      startCorruptionDetection: async () => ({ status: 'running' }),
      getFetchOptions: (options) => options ?? {}
    }
  });
  page = heldPage(
    () => draw(() => Manager({ authMode: 'authenticated', mockMode: false })),
    unmount
  );
  const shown = () => elementsIn(page.drawOnce(), () => undefined);
  const heldOf = (api) => page.reads.filter((read) => read.api === api);

  try {
    await page.settle();
    await page.answer(heldOf('cached'), cachedCorruptionScan);

    // Load steam's details completely first.
    expanderFor(shown(), 'steam').props.onClick();
    await page.settle();
    await page.answer(heldOf('details'), DETAIL_ROWS);
    assert.deepEqual(
      shown().find((element) => element.type?.name === 'CorruptionChunkList')?.props.chunks,
      DETAIL_ROWS,
      'steam details were not loaded'
    );

    // Start a background saved-scan read, then click Scan so hadInFlightRead is true.
    hub.deliver('DatabaseResetProgress', { status: 'completed' });
    await page.settle();
    assert.equal(heldOf('cached').length, 1, 'reset sent no saved-scan read');

    const scanAction = shown().find(
      (element) =>
        element.type?.name === 'ActionMenuItem' && element.props.children === 'common.scan'
    );
    scanAction.props.onClick();
    await page.settle();
    await page.answer(heldOf('cached'), cachedCorruptionScan);

    runs = [QUEUED_SCAN];
    await page.settle();

    const tree = shown();
    assert.equal(
      expanderFor(tree, 'steam')?.props['aria-expanded'],
      true,
      'loaded steam row was collapsed even though its details were already loaded'
    );
    assert.deepEqual(
      tree.find((element) => element.type?.name === 'CorruptionChunkList')?.props.chunks,
      DETAIL_ROWS,
      'loaded steam details disappeared after scan start'
    );
  } finally {
    page.unmount();
  }
});

test('PrefillPanel clears isClearingAllCache on session switch and ignores the retired clear settling', async () => {
  const clears = [];
  const panel = await mountPanel({
    signalR: {
      session: {
        id: 'session-1',
        status: 'Active',
        expiresAt: new Date(Date.now() + 3600000).toISOString(),
        loginAttempt: null,
        maxConcurrentRuns: 1
      },
      hubConnection: { current: { invoke: async () => undefined } }
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? [{ appId: '10', name: 'Portal 2' }] : {})
    }),
    api: {
      getPrefillCachedApps: () => Promise.resolve([{ appId: '10' }]),
      getPrefillCacheStatus: () => Promise.resolve({ outdatedAppIds: [], unknownAppIds: [] }),
      clearAllPrefillCache: () => {
        const gate = deferred();
        clears.push(gate);
        return gate.promise;
      }
    }
  });

  try {
    await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await panel.settle();
    const firstClear = panel.propsOf('GameSelectionModal').onClearAllCache();
    await panel.settle();
    assert.equal(
      panel.propsOf('GameSelectionModal').isClearingAllCache,
      true,
      'first clear did not set isClearingAllCache'
    );

    // Switch to a new session while the first clear is still in flight.
    panel.signalR.session = { ...panel.signalR.session, id: 'session-2' };
    await panel.settle();
    assert.equal(
      panel.propsOf('GameSelectionModal').isClearingAllCache,
      false,
      'session switch left isClearingAllCache true'
    );

    // Reopen on session-2 and start a second clear while the first is still pending.
    await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await panel.settle();
    const secondClear = panel.propsOf('GameSelectionModal').onClearAllCache();
    await panel.settle();
    assert.equal(
      panel.propsOf('GameSelectionModal').isClearingAllCache,
      true,
      'second clear did not set isClearingAllCache'
    );

    // Settling the retired first clear must not clear the second clear's busy flag.
    clears[0].resolve(undefined);
    await firstClear;
    await panel.settle();
    assert.equal(
      panel.propsOf('GameSelectionModal').isClearingAllCache,
      true,
      'retired first clear cleared the second clear busy flag'
    );

    // Settling the second clear ends its busy flag.
    clears[1].resolve(undefined);
    await secondClear;
    await panel.settle();
    assert.equal(
      panel.propsOf('GameSelectionModal').isClearingAllCache,
      false,
      'second clear did not clear isClearingAllCache on completion'
    );
  } finally {
    panel.unmount();
  }
});

test('ScheduledPrefillConfigModal clears game selection loading and loaded state when identity changes', async () => {
  const { hooks, draw, unmount } = hookStore();
  const heldRequests = [];
  const Modal = make(
    MODAL_FILE,
    'ScheduledPrefillConfigModal',
    withStubs(
      MODAL_FILE,
      {
        React: { ...React, ...hooks },
        ...hooks,
        useTranslation: () => ({ t }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useReconnectRefetch: () => undefined,
        useConnectionLost: () => false,
        useRefusedSave: () => ({
          save: () => undefined,
          latest: { current: null },
          refusal: null,
          putBack: () => undefined,
          startOver: () => undefined
        }),
        getErrorMessage: (error) => error.message,
        isAbortError: (error) => error?.name === 'AbortError',
        getPersistentServiceId: () => 'steam',
        isScheduledPrefillAnonymousService: () => false,
        ApiError: Error,
        ApiService: {
          getPersistentPrefillGames: (_service, signal) => {
            const gate = abortableHold(signal);
            heldRequests.push({ gate, signal });
            return gate.promise;
          }
        },
        ScheduledPrefillPlatformsPanel: inert('ScheduledPrefillPlatformsPanel'),
        GameSelectionModal: inert('GameSelectionModal')
      },
      inert
    )
  );

  const schedule = {
    id: 'schedule-1',
    name: 'Nightly',
    enabled: true,
    preset: 'Selected',
    selectedAppIds: [],
    operatingSystems: ['Windows'],
    maxConcurrency: { mode: 'Auto', value: 4 }
  };
  const currentProps = {
    target: {
      opening: 1,
      serviceKey: 'steam',
      scheduleId: 'schedule-1',
      name: 'Nightly',
      create: true,
      schedule
    },
    container: {
      sessionId: 'session-1',
      isRunning: true,
      isAuthenticated: true,
      needsRelogin: false
    },
    identity: 'account-a',
    onClose: () => undefined,
    onSaved: () => undefined,
    onLoaded: () => undefined
  };

  let drawn = [];
  const render = () => {
    drawn = elementsIn(
      draw(() => Modal(currentProps)),
      () => undefined
    );
  };
  const settle = async () => {
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      render();
    }
  };
  const propsOf = (name) => {
    const match = drawn.find((element) => element.type?.name === name);
    assert.ok(match, `${name} was not drawn`);
    return match.props;
  };

  try {
    render();
    await settle();

    // Open game selection under account-a while the initial games fetch stays pending.
    propsOf('ScheduledPrefillPlatformsPanel').onSelectGames();
    await settle();
    assert.equal(heldRequests.length, 1, 'opening game selection sent no games read');
    assert.equal(
      propsOf('ScheduledPrefillPlatformsPanel').gameSelectionLoading,
      true,
      'panel did not show gameSelectionLoading while initial games read was out'
    );
    assert.equal(
      propsOf('GameSelectionModal').isLoading,
      true,
      'picker did not show isLoading while initial games read was out'
    );

    // Switch identity while the games read is still pending and target stays open.
    currentProps.identity = 'account-b';
    await settle();
    assert.equal(heldRequests[0].signal.aborted, true, 'identity change did not abort games read');
    assert.equal(
      propsOf('ScheduledPrefillPlatformsPanel').gameSelectionLoading,
      false,
      'identity change left gameSelectionLoading true with no read in flight'
    );
    assert.equal(
      propsOf('GameSelectionModal').isLoading,
      false,
      'identity change left picker isLoading true'
    );

    // Now verify gameLoaded resets too: load once under account-b, trigger a refresh, then switch identity.
    propsOf('ScheduledPrefillPlatformsPanel').onSelectGames();
    await settle();
    assert.equal(heldRequests.length, 2, 'reopening under account-b sent no games read');
    heldRequests[1].gate.resolve({
      games: [{ appId: '10', name: 'Portal 2' }],
      cachedAppIds: [],
      outdatedAppIds: [],
      unknownAppIds: []
    });
    await settle();
    assert.equal(
      propsOf('GameSelectionModal').isLoading,
      false,
      'picker stayed loading after games answered'
    );

    currentProps.identity = 'account-c';
    await settle();
    // Reopening under account-c must treat the library as unloaded so isLoading shows during its first read.
    propsOf('ScheduledPrefillPlatformsPanel').onSelectGames();
    await settle();
    assert.equal(heldRequests.length, 3, 'reopening under account-c sent no games read');
    assert.equal(
      propsOf('ScheduledPrefillPlatformsPanel').gameSelectionLoading,
      true,
      'identity change left gameLoaded true, hiding loading on the new identity first read'
    );
  } finally {
    unmount();
  }
});
