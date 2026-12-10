import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';
import { eventHub } from './component-hooks.mjs';
import { passThrough, withStubs } from './component-tree.mjs';
import { slot } from './failure-attempt.mjs';
import {
  bindLifted,
  compileToUrl,
  declaredValue,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  make,
  parseSource
} from './transpile-module.mjs';

/**
 * Bulk cache removal when one or more selected services use the no-log removal path:
 * - BulkRemovalContext passes per-service limits to removeServiceFromCache, owns
 *   `unmapped_file_removal` cards so no second card opens, and moves the batch progress bar from
 *   running `OperationUpdated` events while ignoring queued ones.
 * - GameCacheDetector snapshots service names when the bulk dialog opens, checks no-log paths,
 *   starts one unmapped count only when no-log services exist, renders only the selected no-log
 *   rows (including 0-file rows), disables Confirm until checked/counted, and attaches limits only
 *   to no-log entries.
 */

const DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const BULK_CONTEXT = 'src/contexts/BulkRemovalContext/BulkRemovalContext.tsx';
const SERVICES_LIST = 'src/components/modals/cache/UnmappedCountServicesList.tsx';

const noop = () => undefined;
const bulkSource = parseSource(BULK_CONTEXT, ts.ScriptKind.TSX);

const bulkPathEffect = liftHookCallback(DETECTOR, 'useEffect', 'ApiService.getNoLogServices');
const countEffect = liftHookCallback(DETECTOR, 'useEffect', 'Could not start the cache file count');
const openBulkConfirmSource = liftConstArrow(DETECTOR, 'openBulkConfirm');
const closeBulkConfirmSource = liftConstArrow(DETECTOR, 'closeBulkConfirm');
const buildBulkEntriesSource = liftConstArrow(DETECTOR, 'buildBulkServiceEntries');
const bulkCountedRowsSource = liftConstArrow(DETECTOR, 'bulkCountedRows');

const cacheRemovalQueueCall = findSoleNode(
  bulkSource,
  'runCacheQueue call',
  (node) => ts.isCallExpression(node) && node.expression.getText(bulkSource) === 'runCacheQueue'
);

const processItemSource = cacheRemovalQueueCall.arguments[0].properties
  .find((prop) => ts.isPropertyAssignment(prop) && prop.name.getText(bulkSource) === 'processItem')
  .initializer.getText(bulkSource);

const followBatchItemSource = liftConstArrow(BULK_CONTEXT, 'followBatchItem');

const UnmappedCountServicesList = make(
  SERVICES_LIST,
  'UnmappedCountServicesList',
  withStubs(SERVICES_LIST, {
    React,
    useTranslation: () => ({
      t: (key, options) => (options ? `${key}:${options.formattedCount}:${options.size}` : key)
    }),
    Badge: ({ children }) => React.createElement('span', { className: 'badge' }, children),
    CustomScrollbar: passThrough,
    formatBytes: (bytes) => `${bytes} B`,
    formatCount: (count) => String(count),
    formatServiceLabel: (service) => service
  })
);

const { classifyGameFromCacheInfo } = await import(
  await compileToUrl('../src/components/features/management/game-detection/gameRemovalEntity.ts', {
    '@utils/gameDetection': await compileToUrl('../src/utils/gameDetection.ts')
  })
);

const flush = () => new Promise((resolve) => setTimeout(resolve, 15));

test('BulkRemovalContext owns unmapped_file_removal, sends limits, and moves progress on running OperationUpdated only', async () => {
  const queueInit = cacheRemovalQueueCall.getText(bulkSource);
  assert.ok(
    queueInit.includes("'unmapped_file_removal'"),
    'cacheRemovalQueue itemTypes must include unmapped_file_removal so no second card opens'
  );

  const hub = eventHub();
  let resolveEnd;
  const followBatchItem = bindLifted(followBatchItemSource, {
    on: hub.on,
    off: hub.off,
    runsRef: { current: [] },
    waitForRunEnd: () =>
      new Promise((resolve) => {
        resolveEnd = resolve;
      })
  });

  const serviceCalls = [];
  const followCalls = [];
  const percents = [];
  const settled = [];
  const processItem = bindLifted(processItemSource, {
    classifyGameFromCacheInfo,
    ApiService: {
      removeServiceFromCache: async (name, limits) => {
        serviceCalls.push({ name, limits });
        return { operationId: `op-${name}` };
      }
    },
    followBatchItem: (options) => {
      followCalls.push(options);
      return followBatchItem(options);
    },
    onPercent: (pct) => percents.push(pct),
    onStarted: noop,
    settleBatchItem: ({ end }) => {
      settled.push(end);
      return end.status === 'completed';
    },
    warned: 0,
    needsCount: 0,
    refusedCount: 0,
    isSameGameKey: () => false
  });

  const ctx = {
    isCanceled: () => false,
    onProgress: noop,
    setOperationId: noop,
    onItemOperation: noop,
    onItemRequestStarted: noop,
    onItemRequestSettled: noop,
    ownsOperation: () => true
  };

  // No-log service entry: passes limits, subscribes to OperationUpdated, ignores queued rows,
  // and moves the batch progress bar on running OperationUpdated rows.
  const noLogRun = processItem(
    {
      kind: 'service',
      service: { service_name: 'riot' },
      limits: { maxFiles: 12, maxBytes: 4096 }
    },
    ctx
  );
  await flush();
  assert.deepEqual(serviceCalls[0], {
    name: 'riot',
    limits: { maxFiles: 12, maxBytes: 4096 }
  });
  assert.equal(followCalls[0].progressEvent, 'OperationUpdated');

  hub.deliver('OperationUpdated', {
    operationId: 'op-riot',
    status: 'queued',
    percentComplete: 55
  });
  assert.deepEqual(percents, [], 'queued OperationUpdated must not move progress early');

  hub.deliver('OperationUpdated', {
    operationId: 'op-riot',
    status: 'running',
    percentComplete: 42
  });
  assert.deepEqual(percents, [42], 'running OperationUpdated must move the batch progress bar');

  resolveEnd({ operationId: 'op-riot', status: 'completed' });
  await noLogRun;
  assert.equal(settled[0].status, 'completed');

  // Logged service entry: omits limits and subscribes to ServiceRemovalProgress.
  const loggedRun = processItem({ kind: 'service', service: { service_name: 'steam' } }, ctx);
  await flush();
  assert.deepEqual(serviceCalls[1], { name: 'steam', limits: undefined });
  assert.equal(followCalls[1].progressEvent, 'ServiceRemovalProgress');
  resolveEnd({ operationId: 'op-steam', status: 'completed' });
  await loggedRun;
});

test('bulk dialog snapshots selected names on open, checks paths, counts once for no-log, renders only selected no-log rows including zero-file rows, and attaches limits only to no-log services', async () => {
  const checkedServices = slot(null);
  const noLogServices = slot(null);
  const pathCheckError = slot(null);
  const pathChecking = slot(false);
  const countExpiresAt = slot(null);
  const confirmSelected = slot(false);
  const showAll = slot(false);

  const openBulkConfirm = bindLifted(openBulkConfirmSource, {
    setBulkCheckedServices: checkedServices.set,
    setBulkNoLogServices: noLogServices.set,
    setBulkPathCheckError: pathCheckError.set,
    setBulkCountExpiresAt: countExpiresAt.set,
    setConfirmRemoveSelected: confirmSelected.set,
    setShowRemoveAllConfirm: showAll.set
  });

  const closeBulkConfirm = bindLifted(closeBulkConfirmSource, {
    setShowRemoveAllConfirm: showAll.set,
    setConfirmRemoveSelected: confirmSelected.set,
    setBulkCheckedServices: checkedServices.set,
    setBulkNoLogServices: noLogServices.set,
    setBulkPathCheckError: pathCheckError.set,
    setBulkPathChecking: pathChecking.set,
    setBulkCountExpiresAt: countExpiresAt.set
  });

  const selected = [
    { service_name: 'steam' },
    { service_name: 'riot' },
    { service_name: 'origin' }
  ];
  openBulkConfirm('selected', selected);
  assert.deepEqual(checkedServices.value, ['steam', 'riot', 'origin']);
  assert.equal(noLogServices.value, null);
  assert.equal(confirmSelected.value, true);

  // Path check runs against the snapshotted list.
  const pathChecks = [];
  const stopPathCheck = bindLifted(bulkPathEffect, {
    bulkDialogOpen: true,
    bulkCheckedServices: checkedServices.value,
    ApiService: {
      getNoLogServices: async (names) => {
        pathChecks.push(names);
        return ['riot', 'origin'];
      }
    },
    setBulkNoLogServices: noLogServices.set,
    setBulkPathCheckError: pathCheckError.set,
    setBulkPathChecking: pathChecking.set,
    failedAttempt: (text) => ({ attempt: 1, text }),
    getErrorMessage: (err) => String(err)
  })();
  await flush();
  stopPathCheck();
  assert.deepEqual(pathChecks, [['steam', 'riot', 'origin']]);
  assert.deepEqual(noLogServices.value, ['riot', 'origin']);

  // Confirm is disabled while counting, and the count effect starts one unscoped unmapped count.
  const countStarts = [];
  const files = slot(null);
  const bytes = slot(null);
  const countedServices = slot([]);
  const countFailed = slot(false);
  const stopCount = bindLifted(countEffect, {
    gameToRemove: null,
    serviceToRemove: null,
    unmappedRemovalOpen: false,
    bulkNeedsUnmappedCount: true,
    ApiService: {
      startUnmappedCacheFileCount: async () => {
        countStarts.push('unmapped');
        return { operationId: 'bulk-count-1' };
      },
      getCacheFileCountStatus: async () => ({
        operationId: 'bulk-count-1',
        isProcessing: false,
        cacheFilesFound: 50,
        bytesFound: 5000,
        expiresAt: '2026-12-09T14:00:00Z',
        unmappedServices: [
          { service: 'riot', file_count: 10, total_bytes: 1000, sample_urls: [] },
          { service: 'unselected_svc', file_count: 40, total_bytes: 4000, sample_urls: [] }
        ]
      }),
      stopCacheFileCount: async () => undefined
    },
    classifyGameFromCacheInfo,
    setCacheFileCount: files.set,
    setCacheFileBytes: bytes.set,
    setCountRemovalPath: noop,
    setCountExpiryByTarget: noop,
    setBulkCountExpiresAt: countExpiresAt.set,
    targetScopeOf: () => null,
    setCountStage: noop,
    setCountPercent: noop,
    setCountFailed: countFailed.set,
    setCountFailures: noop,
    setCountStarting: noop,
    setCountedUnmappedServices: countedServices.set,
    setUnmappedRemovalError: noop,
    setBackgroundableCountId: noop,
    backgroundedCountRef: { current: null },
    pollCountRef: { current: null },
    COUNT_POLL_INTERVAL_MS: 5,
    COUNT_CANCEL_RETRY_MS: 50
  })();
  await flush();
  await flush();
  stopCount();
  assert.deepEqual(countStarts, ['unmapped']);
  assert.equal(files.value, 50);
  assert.equal(countExpiresAt.value, '2026-12-09T14:00:00Z');

  // Rendered rows contain only selected no-log services, including 0-file rows for absent ones,
  // and omit both logged services and unselected unmapped services.
  const bulkCountedRows = bindLifted(bulkCountedRowsSource, {
    bulkNeedsUnmappedCount: true,
    cacheFileCount: files.value,
    bulkNoLogServices: noLogServices.value,
    countedUnmappedServices: countedServices.value
  })();
  assert.deepEqual(bulkCountedRows, [
    { service: 'riot', file_count: 10, total_bytes: 1000, sample_urls: [] },
    { service: 'origin', file_count: 0, total_bytes: 0, sample_urls: [] }
  ]);
  const markup = renderToStaticMarkup(
    React.createElement(UnmappedCountServicesList, { services: bulkCountedRows })
  );
  assert.ok(markup.includes('riot'), 'selected no-log service riot is shown');
  assert.ok(markup.includes('origin'), 'selected zero-file no-log service origin is shown');
  assert.ok(!markup.includes('steam'), 'logged service steam is omitted from unmapped list');
  assert.ok(!markup.includes('unselected_svc'), 'unselected service is omitted from unmapped list');

  // Entry builder attaches exact limits only to no-log services (and {0,0} when absent from count).
  const entries = bindLifted(buildBulkEntriesSource, {
    bulkNoLogServices: noLogServices.value,
    countedUnmappedServices: countedServices.value
  })(selected);
  assert.deepEqual(entries, [
    { kind: 'service', service: { service_name: 'steam' } },
    {
      kind: 'service',
      service: { service_name: 'riot' },
      limits: { maxFiles: 10, maxBytes: 1000 }
    },
    {
      kind: 'service',
      service: { service_name: 'origin' },
      limits: { maxFiles: 0, maxBytes: 0 }
    }
  ]);

  // Closing the bulk dialog clears all bulk path/count state.
  closeBulkConfirm();
  assert.equal(checkedServices.value, null);
  assert.equal(noLogServices.value, null);
  assert.equal(pathCheckError.value, null);
  assert.equal(countExpiresAt.value, null);
});

test('all-logged selection skips unmapped count and leaves confirm enabled; failed path check or failed count disables confirm', () => {
  const scope = {
    bulkDialogOpen: true,
    bulkNoLogServices: [],
    bulkPathCheckError: null,
    bulkNeedsUnmappedCount: false,
    cacheFileCount: null,
    countFailed: false
  };
  for (const name of [
    'bulkCheckingPaths',
    'bulkCounting',
    'bulkFailed',
    'bulkConfirmBusy',
    'bulkConfirmDisabled'
  ]) {
    scope[name] = declaredValue(DETECTOR, name, scope);
  }
  assert.equal(scope.bulkConfirmDisabled, false, 'all-logged selection enables Confirm at once');

  const pathFailed = {
    bulkDialogOpen: true,
    bulkNoLogServices: null,
    bulkPathCheckError: { attempt: 1, text: 'network failed' },
    bulkNeedsUnmappedCount: false,
    cacheFileCount: null,
    countFailed: false
  };
  for (const name of [
    'bulkCheckingPaths',
    'bulkCounting',
    'bulkFailed',
    'bulkConfirmBusy',
    'bulkConfirmDisabled'
  ]) {
    pathFailed[name] = declaredValue(DETECTOR, name, pathFailed);
  }
  assert.equal(pathFailed.bulkConfirmDisabled, true, 'failed path check disables Confirm');

  const countErrored = {
    bulkDialogOpen: true,
    bulkNoLogServices: ['riot'],
    bulkPathCheckError: null,
    bulkNeedsUnmappedCount: true,
    cacheFileCount: null,
    countFailed: true
  };
  for (const name of [
    'bulkCheckingPaths',
    'bulkCounting',
    'bulkFailed',
    'bulkConfirmBusy',
    'bulkConfirmDisabled'
  ]) {
    countErrored[name] = declaredValue(DETECTOR, name, countErrored);
  }
  assert.equal(countErrored.bulkConfirmDisabled, true, 'failed unmapped count disables Confirm');
});
