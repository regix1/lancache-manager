import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { quietConsole, turn } from './component-hooks.mjs';
import { ApiError, createDialogHarness, namedGame, noop } from './count-dialog-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  appTranslator,
  compileToUrl,
  findSoleNode,
  loadNotificationModules,
  moduleUrl,
  operationRunRow,
  parseSource,
  pushRun,
  transpile
} from './transpile-module.mjs';

globalThis.countBackgroundTranslator = appTranslator;
const appI18nUrl = moduleUrl('export default globalThis.countBackgroundTranslator;');

/**
 * A game or service removal dialog can hand its running cache-file count off to the background,
 * close without canceling it, and join that same count when the user opens Remove again.
 *
 * Each case runs the shipped count effect, background handler, modal footer, plural translator,
 * and run store against controlled mocks.
 */

test('Count in background closes without canceling, and reopening joins the same count without canceling on close', async () => {
  const starts = [];
  const backgrounds = [];
  const cancels = [];
  let finished = false;
  const api = {
    startNamedGameCacheFileCount: (service, name) => {
      starts.push([service, name]);
      return Promise.resolve(
        starts.length === 1
          ? { operationId: 'count-val-1', status: 'running' }
          : { operationId: 'count-val-1', status: 'running', background: true }
      );
    },
    keepCacheFileCountInBackground: (operationId) => {
      backgrounds.push(operationId);
      return Promise.resolve();
    },
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve(
        finished
          ? { operationId, isProcessing: false, cacheFilesFound: 42, bytesFound: 4200 }
          : {
              operationId,
              isProcessing: true,
              stageKey: 'signalr.gameRemove.cache.sweeping',
              context: { count: 7 }
            }
      ),
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };

  const harness = createDialogHarness(api);
  const cleanupFirst = harness.open();
  let cleanupSecond = noop;
  try {
    await turn();
    await turn();

    assert.equal(harness.state.backgroundableId.value, 'count-val-1');
    assert.equal(typeof harness.modalProps().onBackground, 'function');

    await harness.clickBackground();
    cleanupFirst();
    await turn();

    assert.deepEqual(backgrounds, ['count-val-1']);
    assert.equal(
      harness.state.game.value,
      null,
      'dialog must close after moving count to background'
    );
    assert.deepEqual(cancels, [], 'backgrounded count must not be canceled when dialog closes');

    // Reopen the same game: server answers with background: true and count finishes.
    finished = true;
    harness.state.game.set(namedGame);
    cleanupSecond = harness.open();
    await turn();
    await turn();

    assert.equal(harness.state.files.value, 42);
    assert.equal(harness.state.bytes.value, 4200);
    assert.equal(harness.modalProps().onBackground, undefined);

    cleanupSecond();
    await turn();
    assert.deepEqual(cancels, [], 'closing after joining a background count must not cancel it');
  } finally {
    cleanupFirst();
    cleanupSecond();
  }
});

test('a failed background POST keeps the dialog open with the failure inside it and only that button shows busy', async () => {
  const post = deferred();
  const cancels = [];
  let postCalls = 0;
  const api = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-fail-1', status: 'running' }),
    keepCacheFileCountInBackground: () => {
      postCalls += 1;
      return post.promise;
    },
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.gameRemove.cache.sweeping'
      }),
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };

  const harness = createDialogHarness(api);
  const cleanup = harness.open();
  let closed = false;
  try {
    await turn();
    await turn();

    const firstClick = harness.clickBackground();
    const secondClick = harness.clickBackground();
    assert.equal(postCalls, 1, 'repeat click while busy must be ignored');
    assert.equal(harness.state.backgroundBusy.value, true);

    const buttonsWhileBusy = harness.renderFooterButtons();
    assert.equal(buttonsWhileBusy.length, 3);
    assert.match(buttonsWhileBusy[0], /aria-disabled="true"/, 'background button must be busy');
    assert.match(buttonsWhileBusy[0], /<svg\b/, 'background button must show spinner');
    assert.doesNotMatch(
      buttonsWhileBusy[1],
      /\sdisabled(?:\s|>|=)/,
      'Cancel must not disable while background request runs'
    );

    post.reject(
      new ApiError({
        status: 500,
        kind: 'http',
        body: { error: 'Server error' },
        message: 'Server error'
      })
    );
    await Promise.all([firstClick, secondClick]);

    assert.equal(harness.state.game.value, namedGame, 'dialog must stay open on failure');
    assert.equal(harness.state.backgroundBusy.value, false, 'busy state must clear after failure');
    assert.equal(harness.state.removalError.value?.text, 'Server error');

    cleanup();
    closed = true;
    await turn();
    assert.deepEqual(
      cancels,
      ['count-fail-1'],
      'closing after a failed background POST must cancel the count'
    );
  } finally {
    if (!closed) cleanup();
  }
});

test('a queued count offers Count in background while waiting, closes without canceling, and joined counts stay without the button', async () => {
  // While still waiting in the queue with no stageKey, Count in background is shown and closes without stop.
  const waitingBackgrounds = [];
  const waitingCancels = [];
  const waitingApi = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-wait-1', status: 'queued' }),
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true
      }),
    keepCacheFileCountInBackground: (operationId) => {
      waitingBackgrounds.push(operationId);
      return Promise.resolve();
    },
    stopCacheFileCount: (operationId) => {
      waitingCancels.push(operationId);
      return Promise.resolve();
    }
  };

  const waitingHarness = createDialogHarness(waitingApi);
  const cleanupWaiting = waitingHarness.open();
  try {
    await turn();
    await turn();

    assert.equal(waitingHarness.state.backgroundableId.value, 'count-wait-1');
    assert.equal(typeof waitingHarness.modalProps().onBackground, 'function');
    const [secondary] = waitingHarness.renderFooterButtons();
    assert.doesNotMatch(secondary, /\binvisible\b/);
    assert.doesNotMatch(secondary, /aria-hidden="true"/);
    assert.doesNotMatch(secondary, /tabindex="-1"/);

    await waitingHarness.clickBackground();
    cleanupWaiting();
    await turn();

    assert.deepEqual(waitingBackgrounds, ['count-wait-1']);
    assert.equal(waitingHarness.state.game.value, null);
    assert.deepEqual(waitingCancels, []);
  } finally {
    cleanupWaiting();
  }

  // Once the queue starts the count, its poll carries a stageKey and the button appears.
  const backgrounds = [];
  const cancels = [];
  const promotedApi = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-wait-1', status: 'queued' }),
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.gameRemove.counting.starting'
      }),
    keepCacheFileCountInBackground: (operationId) => {
      backgrounds.push(operationId);
      return Promise.resolve();
    },
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };

  const promotedHarness = createDialogHarness(promotedApi);
  const cleanupPromoted = promotedHarness.open();
  try {
    await turn();
    await turn();

    assert.equal(promotedHarness.state.backgroundableId.value, 'count-wait-1');
    assert.equal(typeof promotedHarness.modalProps().onBackground, 'function');
    const [secondary] = promotedHarness.renderFooterButtons();
    assert.doesNotMatch(secondary, /\binvisible\b/);
    assert.doesNotMatch(secondary, /aria-hidden="true"/);
    assert.doesNotMatch(secondary, /tabindex="-1"/);

    await promotedHarness.clickBackground();
    cleanupPromoted();
    await turn();

    assert.deepEqual(backgrounds, ['count-wait-1']);
    assert.equal(promotedHarness.state.game.value, null);
    assert.deepEqual(cancels, []);
  } finally {
    cleanupPromoted();
  }

  // A joined background count stays without the button even when its running poll carries stageKey.
  const joinedApi = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-joined-2', status: 'running', background: true }),
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.gameRemove.cache.sweeping'
      }),
    stopCacheFileCount: () => Promise.resolve()
  };

  const joinedHarness = createDialogHarness(joinedApi);
  const cleanupJoined = joinedHarness.open();
  try {
    await turn();
    await turn();

    assert.equal(joinedHarness.state.backgroundableId.value, null);
    assert.equal(joinedHarness.modalProps().onBackground, undefined);
  } finally {
    cleanupJoined();
  }
});

test('closing before a joined start (background: true) resolves does not cancel the count', async () => {
  const start = deferred();
  const cancels = [];
  const api = {
    startNamedGameCacheFileCount: () => start.promise,
    getCacheFileCountStatus: () => new Promise(noop),
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };

  const harness = createDialogHarness(api);
  const cleanup = harness.open();
  await turn();

  cleanup();
  start.resolve({ operationId: 'count-joined-1', status: 'running', background: true });
  await turn();
  await turn();

  assert.deepEqual(cancels, []);
});

test('translateRecoveryStage resolves plural sweeping keys with file counts', async () => {
  const stageKeyUrl = await compileToUrl('../src/utils/stageKeyMessage.ts', {
    '@/i18n': appI18nUrl
  });
  const { translateRecoveryStage } = await import(stageKeyUrl);

  assert.equal(
    translateRecoveryStage(
      'signalr.gameRemove.cache.sweeping',
      { count: 3 },
      'modals.cacheRemoval.counting'
    ),
    "Checking the rest of the cache for this game's files: 3 files checked"
  );
  assert.equal(
    translateRecoveryStage(
      'signalr.gameRemove.cache.sweeping',
      { count: 1 },
      'modals.cacheRemoval.counting'
    ),
    "Checking the rest of the cache for this game's files: 1 file checked"
  );
  assert.equal(
    translateRecoveryStage(
      'signalr.serviceRemove.cache.sweeping',
      { count: 3 },
      'modals.cacheRemoval.counting'
    ),
    "Checking the rest of the cache for this service's files: 3 files checked"
  );
});

test('409 countNotRunning polls once and shows the finished number, and survives a racing empty poll', async () => {
  // A 409 triggers an immediate status poll and shows the finished number with no error.
  let pollCalls = 0;
  const apiDirect = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-409-a', status: 'running' }),
    keepCacheFileCountInBackground: () =>
      Promise.reject(
        new ApiError({
          status: 409,
          kind: 'conflict',
          body: { stageKey: 'errors.cache.countNotRunning', error: 'Not running' },
          message: 'Not running'
        })
      ),
    getCacheFileCountStatus: (operationId) => {
      pollCalls += 1;
      if (pollCalls === 1) {
        return Promise.resolve({
          operationId,
          isProcessing: true,
          stageKey: 'signalr.gameRemove.cache.sweeping'
        });
      }
      return Promise.resolve({
        operationId,
        isProcessing: false,
        cacheFilesFound: 19,
        bytesFound: 1900
      });
    },
    stopCacheFileCount: () => Promise.resolve()
  };

  const direct = createDialogHarness(apiDirect);
  const cleanupDirect = direct.open();
  try {
    await turn();
    await turn();
    assert.equal(pollCalls, 1);

    await direct.clickBackground();
    assert.equal(pollCalls, 2, '409 must trigger an immediate status poll');
    assert.equal(direct.state.files.value, 19);
    assert.equal(direct.state.bytes.value, 1900);
    assert.equal(direct.state.failed.value, false);
    assert.equal(direct.state.removalError.value, null);
    assert.equal(
      direct.state.game.value,
      namedGame,
      'dialog stays open showing the finished count'
    );
  } finally {
    cleanupDirect();
  }

  // The regular poll takes the answer first and the 409 extra poll comes back empty.
  const regularPoll = deferred();
  const extraPoll = deferred();
  let racePolls = 0;
  const apiRace = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-409-race', status: 'running' }),
    keepCacheFileCountInBackground: () =>
      Promise.reject(
        new ApiError({
          status: 409,
          kind: 'conflict',
          body: { stageKey: 'errors.cache.countNotRunning', error: 'Not running' },
          message: 'Not running'
        })
      ),
    getCacheFileCountStatus: () => {
      racePolls += 1;
      return racePolls === 1 ? regularPoll.promise : extraPoll.promise;
    },
    stopCacheFileCount: () => Promise.resolve()
  };

  const race = createDialogHarness(apiRace);
  const cleanupRace = race.open();
  try {
    await turn();
    await turn();
    assert.equal(racePolls, 1, 'initial regular poll is in flight');

    const bgAttempt = race.clickBackground();
    await turn();
    assert.equal(racePolls, 2, '409 sent the extra poll while regular poll was in flight');

    // Regular poll wins the server's one-shot answer first.
    regularPoll.resolve({
      operationId: 'count-409-race',
      isProcessing: false,
      cacheFilesFound: 27,
      bytesFound: 2700
    });
    await turn();
    assert.equal(race.state.files.value, 27);

    // Extra poll comes back empty because the server dropped the answer after the first read.
    extraPoll.resolve({ operationId: 'count-409-race', isProcessing: false });
    await bgAttempt;

    assert.equal(race.state.files.value, 27, 'empty racing poll must keep the finished number');
    assert.equal(race.state.failed.value, false, 'empty racing poll must not flip countFailed');
    assert.equal(race.state.removalError.value, null, 'empty racing poll must show no failure box');
  } finally {
    cleanupRace();
  }

  // Sub-case B: the 409 extra poll resolves first with the restored count, then the regular poll
  // finishes empty.
  const regularPollB = deferred();
  const extraPollB = deferred();
  let racePollsB = 0;
  const apiRaceB = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-409-race-b', status: 'running' }),
    keepCacheFileCountInBackground: () =>
      Promise.reject(
        new ApiError({
          status: 409,
          kind: 'conflict',
          body: { stageKey: 'errors.cache.countNotRunning', error: 'Not running' },
          message: 'Not running'
        })
      ),
    getCacheFileCountStatus: () => {
      racePollsB += 1;
      return racePollsB === 1 ? regularPollB.promise : extraPollB.promise;
    },
    stopCacheFileCount: () => Promise.resolve()
  };

  const raceB = createDialogHarness(apiRaceB);
  const cleanupRaceB = raceB.open();
  try {
    await turn();
    await turn();
    assert.equal(racePollsB, 1);

    const bgAttemptB = raceB.clickBackground();
    await turn();
    assert.equal(racePollsB, 2);

    extraPollB.resolve({
      operationId: 'count-409-race-b',
      isProcessing: false,
      cacheFilesFound: 27,
      bytesFound: 2700
    });
    await bgAttemptB;

    assert.equal(raceB.state.files.value, 27);
    assert.equal(raceB.state.bytes.value, 2700);
    assert.equal(raceB.state.failed.value, false);
    assert.equal(raceB.state.removalError.value, null);

    regularPollB.resolve({ operationId: 'count-409-race-b', isProcessing: false });
    await turn();

    assert.equal(raceB.state.files.value, 27);
    assert.equal(raceB.state.failed.value, false);
    assert.equal(raceB.state.removalError.value, null);
  } finally {
    cleanupRaceB();
  }

  // Reordered polls: an empty concurrent poll resolves before the 27 poll reaches the browser.
  const regularPollReorder = deferred();
  const extraPollReorder = deferred();
  let reorderPolls = 0;
  const apiReorder = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-409-reorder', status: 'running' }),
    keepCacheFileCountInBackground: () =>
      Promise.reject(
        new ApiError({
          status: 409,
          kind: 'conflict',
          body: { stageKey: 'errors.cache.countNotRunning', error: 'Not running' },
          message: 'Not running'
        })
      ),
    getCacheFileCountStatus: () => {
      reorderPolls += 1;
      return reorderPolls === 1 ? regularPollReorder.promise : extraPollReorder.promise;
    },
    stopCacheFileCount: () => Promise.resolve()
  };

  const reorder = createDialogHarness(apiReorder);
  const cleanupReorder = reorder.open();
  try {
    await turn();
    await turn();
    assert.equal(reorderPolls, 1);

    const bgAttemptReorder = reorder.clickBackground();
    await turn();
    assert.equal(reorderPolls, 2);

    // Empty poll arrives while the second poll is still in flight: must not flash countFailed.
    regularPollReorder.resolve({ operationId: 'count-409-reorder', isProcessing: false });
    await turn();

    assert.equal(
      reorder.state.failed.value,
      false,
      'empty poll while another is in flight must not fail'
    );
    assert.equal(reorder.state.failures.value, 0);

    // Second poll arrives with the finished count.
    extraPollReorder.resolve({
      operationId: 'count-409-reorder',
      isProcessing: false,
      cacheFilesFound: 27,
      bytesFound: 2700
    });
    await bgAttemptReorder;

    assert.equal(reorder.state.files.value, 27);
    assert.equal(reorder.state.bytes.value, 2700);
    assert.equal(reorder.state.failed.value, false);
    assert.equal(reorder.state.failures.value, 0);
    assert.equal(reorder.state.removalError.value, null);
  } finally {
    cleanupReorder();
  }

  // Solo empty poll with no other poll in flight still transitions to countFailed.
  const apiSoloEmpty = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-empty-solo', status: 'running' }),
    getCacheFileCountStatus: (operationId) => Promise.resolve({ operationId, isProcessing: false }),
    stopCacheFileCount: () => Promise.resolve()
  };

  const soloEmpty = createDialogHarness(apiSoloEmpty);
  const cleanupSoloEmpty = soloEmpty.open();
  try {
    await turn();
    await turn();

    assert.equal(soloEmpty.state.files.value, null);
    assert.equal(soloEmpty.state.failed.value, true);
    assert.equal(soloEmpty.state.failures.value, 1);
  } finally {
    cleanupSoloEmpty();
  }
});

test('cache-file count API methods pass AbortSignal.timeout to fetch', async () => {
  const api = parseSource('src/services/api.service.ts');
  const methodText = (name) =>
    findSoleNode(
      api,
      `${name} method`,
      (node) => ts.isMethodDeclaration(node) && node.name.getText(api) === name
    ).getText(api);

  const source = transpile(
    `
    class CountApiService {
      static getFetchOptions(options) { return options; }
      static async handleResponse(response) { return response.body; }
      ${methodText('startCacheFileCount')}
      ${methodText('getCacheFileCountStatus')}
      ${methodText('keepCacheFileCountInBackground')}
      ${methodText('stopCacheFileCount')}
    }
  `,
    ts.ModuleKind.CommonJS
  );

  const calls = [];
  const timeouts = [];
  const fakeAbortSignal = {
    timeout(ms) {
      timeouts.push(ms);
      return new AbortController().signal;
    }
  };
  const CountApi = new Function(
    'fetch',
    'API_BASE',
    'AbortSignal',
    `${source}\nreturn CountApiService;`
  )(
    async (url, options) => {
      calls.push({ url, options });
      return { ok: true, status: 200, body: { operationId: 'op-1', status: 'running' } };
    },
    '/api',
    fakeAbortSignal
  );

  await CountApi.startCacheFileCount('/api/cache/count/unmapped', 'startUnmappedCacheFileCount');
  await CountApi.getCacheFileCountStatus('op-1');
  await CountApi.keepCacheFileCountInBackground('op-1');
  await CountApi.stopCacheFileCount('op-1');

  assert.deepEqual(timeouts, [15000, 10000, 5000, 5000]);
  assert.equal(calls.length, 4);
  for (const call of calls) {
    assert.ok(call.options.signal instanceof AbortSignal);
  }
});

test('a background POST with no answer clears the spinner, says the change may still go through, and cancels on close', async () => {
  const post = deferred();
  const cancels = [];
  let postCalls = 0;
  const api = {
    startNamedGameCacheFileCount: () =>
      Promise.resolve({ operationId: 'count-timeout-1', status: 'running' }),
    keepCacheFileCountInBackground: () => {
      postCalls += 1;
      return post.promise;
    },
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.gameRemove.cache.sweeping'
      }),
    stopCacheFileCount: (operationId) => {
      cancels.push(operationId);
      return Promise.resolve();
    }
  };

  const harness = createDialogHarness(api);
  const cleanup = harness.open();
  let closed = false;
  try {
    await turn();
    await turn();

    const click = harness.clickBackground();
    assert.equal(postCalls, 1);
    assert.equal(harness.state.backgroundBusy.value, true);

    post.reject(new DOMException('The operation was aborted due to timeout', 'TimeoutError'));
    await click;

    assert.equal(postCalls, 1, 'TimeoutError must not auto-retry');
    assert.equal(harness.state.game.value, namedGame, 'dialog stays open on timeout');
    assert.equal(harness.state.backgroundBusy.value, false, 'busy spinner must clear on timeout');
    assert.equal(harness.state.removalError.value?.text, 'common.errors.changeNoAnswer');

    cleanup();
    closed = true;
    await turn();
    assert.deepEqual(
      cancels,
      ['count-timeout-1'],
      'closing after a timed-out background POST must cancel the count'
    );
  } finally {
    if (!closed) cleanup();
  }
});

test('the footer holds the secondary button slot invisible from frame 1 until it applies and after count ends', async () => {
  const start = deferred();
  const api = {
    startNamedGameCacheFileCount: () => start.promise,
    getCacheFileCountStatus: (operationId) =>
      Promise.resolve({
        operationId,
        isProcessing: true,
        stageKey: 'signalr.gameRemove.cache.sweeping'
      }),
    stopCacheFileCount: () => Promise.resolve()
  };

  const harness = createDialogHarness(api);
  const cleanup = harness.open();
  try {
    // Frame 1: before start answers, 3 buttons exist and the secondary slot is held invisible.
    const beforeStart = harness.renderFooterButtons();
    assert.equal(beforeStart.length, 3, 'footer must render 3 buttons from frame 1');
    assert.match(beforeStart[0], /confirmation-modal__secondary/);
    assert.match(beforeStart[0], /\binvisible\b/);
    assert.match(beforeStart[0], /aria-hidden="true"/);
    assert.match(beforeStart[0], /tabindex="-1"/);
    assert.ok(beforeStart[0].includes('modals.cacheRemoval.keepCountingInBackground'));

    // Start answers running: still 3 buttons, secondary slot is now visible and focusable.
    start.resolve({ operationId: 'count-slot-1', status: 'running' });
    await turn();
    await turn();
    const whileRunning = harness.renderFooterButtons();
    assert.equal(whileRunning.length, 3);
    assert.match(whileRunning[0], /confirmation-modal__secondary/);
    assert.doesNotMatch(whileRunning[0], /\binvisible\b/);
    assert.doesNotMatch(whileRunning[0], /aria-hidden="true"/);
    assert.doesNotMatch(whileRunning[0], /tabindex="-1"/);

    // Count finishes: still 3 buttons, secondary slot returns to held invisible.
    harness.state.files.set(12);
    harness.state.bytes.set(1200);
    const afterFinished = harness.renderFooterButtons();
    assert.equal(afterFinished.length, 3);
    assert.match(afterFinished[0], /\binvisible\b/);
    assert.match(afterFinished[0], /aria-hidden="true"/);
    assert.match(afterFinished[0], /tabindex="-1"/);
  } finally {
    cleanup();
  }
});

test('a cacheFileCount run row with target Valorant builds a card whose detailMessage is Valorant', async () => {
  const notifications = await quietConsole(() => loadNotificationModules(appI18nUrl));
  const state = notifications.createRunStoreState();
  const next = pushRun(
    notifications,
    state,
    operationRunRow('count-card-1', {
      operationType: 'cacheFileCount',
      status: 'running',
      message: 'signalr.cacheFileCount.running',
      target: 'Valorant'
    })
  );
  const cards = notifications.deriveNotifications(next, []);
  assert.equal(cards.length, 1, 'expected one cache_file_count card');
  assert.equal(cards[0].type, 'cache_file_count');
  assert.equal(cards[0].detailMessage, 'Valorant');
});
