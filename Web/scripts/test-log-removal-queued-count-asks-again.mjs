import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert } from './component-tree.mjs';
import { countsRow, mountLogRemoval, twoCountReads } from './removal-managers.mjs';

/**
 * A Log Removal row answered `countQueued` waits on a count lock that another holder releases
 * without any event. The card must ask again on its own until the counts come back. Only the
 * newest read decides the row: an older read's counts, taken before the log change whose event
 * started the newer read, never replace the newer read's Queued answer, whichever answers last.
 */

const DatasourceListItem = inert('DatasourceListItem');
const COUNTED_BADGE = '1200 management.logRemoval.labels.entries';

const COUNTED = [countsRow(false, 1200)];
const QUEUED = [countsRow(true)];

/** Time passes with the count lock free: every read the card sends from now on is counted. */
const lockReleased = async (card) => {
  for (let pass = 0; pass < 5; pass += 1) {
    await card.answer([...card.reads], COUNTED);
    card.timers.fireAll();
    await card.settle();
  }
  await card.answer([...card.reads], COUNTED);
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
    const row = () => {
      const item = elementsIn(card.drawOnce()).find(
        (element) => element.type === DatasourceListItem
      );
      return {
        statusBadge: item?.props.statusBadge,
        queued: elementsIn(item?.props.statusIcons).some(
          (element) =>
            element.type?.name === 'Badge' && element.props.children === 'status.words.queued'
        )
      };
    };
    try {
      await card.settle();
      await order.steps(card);
      const afterQueued = row();
      if (!afterQueued.queued || afterQueued.statusBadge !== undefined) {
        wrong.push(
          `${order.name}: once the newest read answered queued the row showed ${JSON.stringify(afterQueued)}, not Queued`
        );
      }
      card.timers.fireAll();
      await card.settle();
      if (card.reads.length !== 1) {
        wrong.push(
          `${order.name}: once the newest read answered queued the card's retry sent ${card.reads.length} counts reads, not 1`
        );
      }
      await lockReleased(card);
      if (row().statusBadge !== COUNTED_BADGE) {
        wrong.push(
          `${order.name}: after the lock holder ended the row still showed ${JSON.stringify(row().statusBadge)} (Queued, no counts)`
        );
      }
    } finally {
      card.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
