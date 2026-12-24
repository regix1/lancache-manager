import assert from 'node:assert/strict';
import test from 'node:test';
import { inert } from './component-tree.mjs';
import {
  countsRow,
  inspectLogRemoval,
  mountLogRemoval,
  twoCountReads
} from './removal-managers.mjs';

/**
 * A Log Removal row answered `countQueued` starts no retry timer; it asks again when the server
 * announces `ServiceCountsChanged` once the log files are free. Only the newest read decides the
 * row: an older read's counts, taken before the newer read started, never replace the newer read's
 * Queued answer, whichever answers last.
 */

const DatasourceListItem = inert('DatasourceListItem');
const COUNTED_BADGE = '1200 management.logRemoval.labels.entries';

const COUNTED = [countsRow(false, 1200)];
const QUEUED = [countsRow(true)];

/** The count lock is free: every read the card sends on ServiceCountsChanged is counted. */
const lockReleased = async (card) => {
  await card.answer([...card.reads], COUNTED);
  await card.settle();
};

const ORDERS = [
  {
    name: 'a background count holds the lock when the card opens',
    steps: async (card) => {
      await card.answer([card.reads[0]], QUEUED);
    }
  },
  {
    name: 'after a removal the newer read answers queued before the older read answers its counts',
    steps: async (card) => {
      const { older, newer } = await twoCountReads(card);
      await card.answer([newer], QUEUED);
      await card.answer([older], COUNTED);
    }
  },
  {
    name: 'after a removal the older read answers its counts before the newer read answers queued',
    steps: async (card) => {
      const { older, newer } = await twoCountReads(card);
      await card.answer([older], COUNTED);
      await card.answer([newer], QUEUED);
    }
  }
];

test('a queued Log Removal row shows its counts once the count lock is free, in every answer order', async () => {
  const wrong = [];
  for (const order of ORDERS) {
    const card = mountLogRemoval({ DatasourceListItem });
    try {
      await card.settle();
      await order.steps(card);
      const afterQueued = inspectLogRemoval(card);
      if (!afterQueued.queuedBadge || afterQueued.statusBadge !== undefined) {
        wrong.push(
          `${order.name}: once the newest read answered queued the row showed ${JSON.stringify({ statusBadge: afterQueued.statusBadge, queuedBadge: afterQueued.queuedBadge })}, not Queued`
        );
      }
      card.timers.fireAll();
      await card.settle();
      if (card.reads.length !== 0) {
        wrong.push(
          `${order.name}: once the newest read answered queued a timer sent ${card.reads.length} counts reads, not 0`
        );
      }
      card.hub.deliver('ServiceCountsChanged', {});
      await card.settle();
      if (card.reads.length !== 1) {
        wrong.push(
          `${order.name}: ServiceCountsChanged sent ${card.reads.length} counts reads, not 1`
        );
      }
      await lockReleased(card);
      if (inspectLogRemoval(card).statusBadge !== COUNTED_BADGE) {
        wrong.push(
          `${order.name}: after the lock holder ended the row still showed ${JSON.stringify(inspectLogRemoval(card).statusBadge)} (Queued, no counts)`
        );
      }
    } finally {
      card.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
