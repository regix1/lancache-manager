import assert from 'node:assert/strict';
import test from 'node:test';
import { bindLifted, liftConstArrow } from './transpile-module.mjs';

/**
 * A bulk removal canceled after some items finished with a warning keeps the warned note in its
 * summary, and still ends as a plain canceled card: gray, not kept until closed.
 */

const finalizeBulkRemovalNotification = bindLifted(
  liftConstArrow(
    'src/components/features/management/game-detection/cacheRemovalHelpers.ts',
    'finalizeBulkRemovalNotification'
  ),
  { FULL_PROGRESS_PERCENT: 100 }
);

const TEXT = {
  completeKey: 'complete',
  partialFailureKey: 'partial',
  canceledKey: 'canceled',
  canceledWithFailuresKey: 'canceledWithFailures'
};

const finalizeCanceled = ({ failed, failureDetail }) => {
  const card = {
    id: 'bulk',
    type: 'bulk_removal',
    status: 'running',
    message: '',
    details: { itemTypes: ['game_removal'], itemOperationIds: ['op-a'] }
  };
  finalizeBulkRemovalNotification({
    id: 'bulk',
    succeeded: 1,
    failed,
    total: 3,
    canceled: true,
    failedAfterCancel: false,
    warned: 1,
    failureDetail,
    t: (key) => key,
    updateNotification: (_id, updates) => {
      Object.assign(card, typeof updates === 'function' ? updates(card) : updates);
    },
    text: TEXT
  });
  return card;
};

test('a canceled batch with a warned item keeps the warned note and its canceled look', () => {
  const card = finalizeCanceled({ failed: 0 });

  assert.equal(card.status, 'canceled');
  assert.equal(card.message, 'canceled');
  assert.equal(card.detailMessage, 'common.notifications.warnings.bulkItemsWarned');
  assert.equal(card.details.canceled, true, 'the card keeps its canceled look');
  assert.equal(card.details.notificationType, undefined, 'the card is not turned amber');
});

test('a canceled batch with failures names their reason beside the warned note', () => {
  const card = finalizeCanceled({ failed: 1, failureDetail: 'needsCount' });

  assert.equal(card.message, 'canceledWithFailures');
  assert.equal(card.detailMessage, 'needsCount common.notifications.warnings.bulkItemsWarned');
});
