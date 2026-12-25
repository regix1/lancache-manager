import assert from 'node:assert/strict';
import test from 'node:test';
import {
  english,
  englishI18n,
  loadNotificationModules,
  locales,
  operationRunRow,
  pushRun
} from './transpile-module.mjs';

/**
 * A run that was canceled or that failed says so on its card. No line of that card says the run
 * processed anything "successfully". A log run that stored entries before it ended names them, and
 * one that stored none has no such line. The shipped registry, completion handler and run store
 * draw the card, in the app's own English.
 */

const modules = await loadNotificationModules(englishI18n);
const LOG_RUN = 'log-run-1';

const ENDINGS = {
  canceled: {
    success: false,
    canceled: true,
    status: 'canceled',
    message: 'signalr.generic.canceled'
  },
  failed: {
    success: false,
    canceled: false,
    status: 'failed',
    message: 'signalr.logProcessing.failed'
  }
};
const COMPLETED = {
  success: true,
  canceled: false,
  status: 'completed',
  message: 'signalr.logProcessing.complete',
  elapsed: 1.2
};

/** The card of a log run that ended as `ending` with `entries` stored entries. */
const logCard = (ending, entries) => {
  const entry = modules.NOTIFICATION_REGISTRY.find(({ type }) => type === 'log_processing');
  const row = (fields) =>
    operationRunRow(LOG_RUN, { operationType: 'logProcessing', name: 'Log Processing', ...fields });
  let state = pushRun(modules, modules.createRunStoreState(), row({}));
  modules.buildCompleteHandler(entry, entry.complete, (operationId, build, source) => {
    state = modules.applyDetail(state, operationId, build, source, { requestSeq: 0 });
  })({
    operationId: LOG_RUN,
    entriesProcessed: entries,
    linesProcessed: entries * 2,
    stageKey: null,
    ...ending
  });
  // The server keeps a failed run in its list until someone closes the card.
  const retained = ending.status === 'failed';
  const ended = row({ status: ending.status, message: ending.message, retained });
  state = pushRun(modules, state, ended);
  const cards = modules.deriveNotifications(state, []);
  assert.equal(cards.length, 1, `the ${ending.status} log run drew ${cards.length} cards`);
  return cards[0];
};

test('the card of a canceled or failed log run names the stored entries and claims no success', () => {
  const wrong = [];
  for (const [name, ending] of Object.entries(ENDINGS))
    for (const entries of [0, 12]) {
      const card = logCard(ending, entries);
      assert.equal(card.status, name);
      const expected =
        entries === 0
          ? undefined
          : locales.en.signalr.logProcessing.recoveryDetail.replace(
              '{{entriesProcessed}}',
              String(entries)
            );
      if (card.detailMessage !== expected)
        wrong.push(`${name} with ${entries} entries stored reads "${card.detailMessage}"`);
    }
  assert.deepEqual(wrong, [], `a log run that did not complete: ${wrong.join('; ')}`);

  assert.match(
    logCard(COMPLETED, 12).detailMessage,
    /^Successfully processed 12 entries/,
    'a completed log run lost its line'
  );
});

/**
 * The maintenance jobs. Their ending event carries the job's `.complete` key however the run ended,
 * and a failed one names its error beside it.
 */
const COMPLETE_KEYS = {
  log_rotation: 'signalr.scheduledRun.logRotation.complete',
  game_image_fetch: 'signalr.scheduledRun.gameImageFetch.complete',
  cache_snapshot: 'signalr.scheduledRun.cacheSnapshot.complete',
  operation_history_cleanup: 'signalr.scheduledRun.operationHistoryCleanup.complete',
  dashboard_cache_warmer: 'signalr.scheduledRun.dashboardCacheWarmer.complete'
};

test('no registered run type claims success on the card of a canceled or failed run', () => {
  const claims = [];
  let checked = 0;
  for (const entry of modules.NOTIFICATION_REGISTRY) {
    if (!entry.complete) continue;
    checked += 1;
    const stageKey = COMPLETE_KEYS[entry.type];
    for (const [name, ending] of Object.entries(ENDINGS))
      modules.buildCompleteHandler(entry, entry.complete, (_operationId, build) => {
        const { message, detailMessage } = build(undefined);
        const text = [message, detailMessage].filter(Boolean).join(' ');
        if (/success/i.test(text) || (stageKey && text.includes(english(stageKey))))
          claims.push(`${entry.type} ${name}: "${text}"`);
      })({
        operationId: 'run-1',
        entriesProcessed: 0,
        linesProcessed: 0,
        // A removal's completion always names what it removed.
        service: 'steam',
        serviceName: 'steam',
        context: { scope: 'service', key: 'steam' },
        ...ending,
        ...(stageKey
          ? {
              stageKey,
              message: undefined,
              error: name === 'failed' ? 'signalr.generic.failed' : null
            }
          : {})
      });
  }
  assert.ok(checked > 0, 'no registered run type has a completion');
  assert.deepEqual(claims, [], `cards that claim success: ${claims.join('; ')}`);
});
