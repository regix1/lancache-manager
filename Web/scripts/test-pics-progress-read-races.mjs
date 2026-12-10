import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, turns } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountProgress, mountRetryStep, running } from './pics-step.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { make, ordersOf } from './transpile-module.mjs';

/**
 * A restored `sessionStorage` progress blob can carry stale schedule fields until the first
 * `/api/depots/rebuild/progress` read settles. Neither a live depot push nor a Retry click before
 * that read answers may mark the stale blob as loaded or discard the fresh schedule fields, and
 * switching into mock mode must retire any in-flight live read across every arrival order.
 */

const CONTEXT = 'src/contexts/PicsProgressContext.tsx';

const mountWithMockToggle = () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const reads = [];
  let mockMode = false;
  const ProgressContext = make(
    CONTEXT,
    'PicsProgressProvider',
    withStubs(CONTEXT, {
      React: { ...React, ...hooks },
      ...hooks,
      useSignalR: () => hub,
      useAuth: () => ({ authMode: 'authenticated', isLoading: false }),
      useReconnectRefetch: () => undefined,
      ApiService: { getFetchOptions: () => ({}) },
      PicsProgressContext: { Provider: 'Provider' },
      sessionStore: { getJSON: () => null, setItem: () => undefined },
      fetch: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    })
  );
  const shown = () => draw(() => ProgressContext({ children: null, mockMode })).props.value;
  return {
    reads,
    shown,
    enableMockMode: () => {
      mockMode = true;
      shown();
    },
    unmount
  };
};

test('depot pushes, retry clicks, and mock mode switches keep progress reads consistent across every arrival order', async () => {
  for (const order of ordersOf(['push', 'read'])) {
    const cached = {
      ...running,
      processedApps: 1000,
      progressPercent: 20,
      crawlIntervalHours: 1,
      crawlIncrementalMode: true
    };
    const page = mountProgress(cached);
    try {
      assert.equal(page.shown().isLoading, true);
      assert.equal(page.reads.length, 1);
      let readAnswered = false;

      for (const item of order) {
        if (item === 'push') {
          page.hub.deliver('DepotMappingProgress', {
            percentComplete: 60,
            processedApps: 3000,
            totalApps: 5000,
            totalBatches: 10,
            processedBatches: 6,
            depotMappingsFound: 1800,
            stageKey: 'signalr.depotMapping.batchProgress',
            context: {}
          });
          if (!readAnswered) {
            assert.equal(
              page.shown().isLoading,
              true,
              `order ${order.join('->')}: a depot push before the initial read answers must keep isLoading true until the read settles`
            );
          }
        } else {
          readAnswered = true;
          page.reads[0].resolve(
            reply(200, {
              ...running,
              processedApps: 1500,
              progressPercent: 30,
              crawlIntervalHours: 6,
              crawlIncrementalMode: 'github'
            })
          );
          await turns(4);
        }
      }

      const settled = page.shown();
      assert.equal(settled.isLoading, false);
      assert.equal(
        settled.progress.crawlIntervalHours,
        6,
        `order ${order.join('->')}: fresh crawlIntervalHours from the read must win over the cached blob`
      );
      assert.equal(
        settled.progress.crawlIncrementalMode,
        'github',
        `order ${order.join('->')}: fresh crawlIncrementalMode from the read must win over the cached blob`
      );
      assert.equal(
        settled.progress.progressPercent,
        60,
        `order ${order.join('->')}: pushed progressPercent must remain applied`
      );
      assert.equal(settled.progress.processedApps, 3000);
    } finally {
      page.unmount();
    }
  }

  for (const order of ordersOf(['retry', 'firstRead'])) {
    const cachedFailure = {
      ...running,
      isProcessing: false,
      status: 'failed',
      crawlIntervalHours: 1,
      crawlIncrementalMode: true,
      startTime: '2026-11-28T00:00:00Z'
    };
    const page = mountProgress(cachedFailure);
    const step = mountRetryStep(null, { usePicsProgress: () => page.shown() });
    try {
      page.shown();
      step.shown();
      assert.equal(page.reads.length, 1);
      let firstReadDone = false;
      let retryDone = null;

      for (const item of order) {
        if (item === 'retry') {
          retryDone = step.retry().props.onClick();
          if (!firstReadDone) {
            assert.equal(
              page.shown().isLoading,
              true,
              `order ${order.join('->')}: pressing Retry before the initial read answers must not clear isLoading on the stale blob`
            );
          }
          step.rebuild.resolve({ started: true });
          await turns(4);
          page.shown();
          step.shown();
        } else {
          firstReadDone = true;
          page.reads[0].resolve(
            reply(200, {
              ...cachedFailure,
              crawlIntervalHours: 6,
              crawlIncrementalMode: 'github'
            })
          );
          await turns(4);
          page.shown();
          step.shown();
        }
      }

      assert.equal(
        page.reads.length,
        2,
        `order ${order.join('->')}: Retry must refresh progress once triggerSteamKitRebuild starts a crawl`
      );
      page.reads[1].resolve(
        reply(200, {
          ...running,
          crawlIntervalHours: 6,
          crawlIncrementalMode: 'github',
          startTime: '2026-11-28T00:01:00Z'
        })
      );
      await retryDone;
      await turns(4);

      const settled = page.shown();
      assert.equal(settled.isLoading, false);
      assert.equal(settled.progress.isProcessing, true);
      assert.equal(settled.progress.crawlIntervalHours, 6);
      assert.equal(settled.progress.crawlIncrementalMode, 'github');
    } finally {
      page.unmount();
    }
  }

  for (const order of ordersOf(['mockOn', 'answerRead'])) {
    const page = mountWithMockToggle();
    try {
      page.shown();
      assert.equal(page.reads.length, 1);

      for (const item of order) {
        if (item === 'mockOn') {
          page.enableMockMode();
        } else {
          page.reads[0].resolve(reply(200, { ...running, depotMappingsFound: 1200 }));
          await turns(4);
          page.shown();
        }
      }

      assert.equal(
        page.shown().progress,
        null,
        `order ${order.join('->')}: an in-flight live read must not overwrite progress after mock mode turns on`
      );
      assert.equal(page.shown().isLoading, false);
    } finally {
      page.unmount();
    }
  }
});
