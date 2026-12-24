import assert from 'node:assert/strict';
import test from 'node:test';
import { readsSentBy } from './component-hooks.mjs';
import { inert } from './component-tree.mjs';
import { countsRow, inspectLogRemoval, mountLogRemoval, readSentOn } from './removal-managers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The server frees the logs before a counts answer reaches the page, so a log removal can end, and
 * announce itself, while the page still waits for counts taken before it. The Log Removal card then
 * reads once more and ends on the counts from after the removal, with one read open at a time. A
 * count that a reader stopped waiting for announces itself too, and that event leads to one more
 * read at most.
 */

const DatasourceListItem = inert('DatasourceListItem');
const BEFORE_REMOVAL = [countsRow(false, 1200)];
const AFTER_REMOVAL = [countsRow(false, 40)];
const QUEUED = [countsRow(true)];
const totalOf = (steam) => `${steam} management.logRemoval.labels.entries`;

/** The ways the card comes to have one counts read out; each returns that read. */
const OPEN_READS = {
  'the first read of the page': async (card) => card.reads[0],
  'a read sent by an event': async (card) => {
    await card.answer([card.reads[0]], BEFORE_REMOVAL);
    return readSentOn(card, 'ServiceCountsChanged');
  },
  'a read sent by a reconnect': async (card) => {
    await card.answer([card.reads[0]], BEFORE_REMOVAL);
    const [read] = await readsSentBy(card, () => card.reconnect());
    return read;
  }
};

/**
 * Runs `events` and the open read's `answer` in every order, each on a fresh card, and returns what
 * `wrongIn` says about each order, with a line for every moment more than one read was open.
 */
const wrongOrders = async (openRead, answer, events, wrongIn) => {
  const wrong = [];
  for (const order of ordersOf(['the answer', ...events])) {
    const card = mountLogRemoval({ DatasourceListItem });
    const name = `${openRead}; ${order.join(', then ')}`;
    try {
      await card.settle();
      const read = await OPEN_READS[openRead](card);
      assert.deepEqual(card.reads, [read], `${name}: the case did not start with one open read`);
      for (const step of order) {
        if (step === 'the answer') {
          await card.answer([read], answer);
        } else {
          card.hub.deliver(step, {});
          await card.settle();
        }
        if (card.reads.length > 1) {
          wrong.push(`${name}: ${card.reads.length} counts reads were open after ${step}`);
        }
      }
      const shown = await wrongIn(card, events);
      if (shown !== null) wrong.push(`${name}: ${shown}`);
    } finally {
      card.unmount();
    }
  }
  return wrong;
};

test('the Log Removal card shows the counts from after a removal that ended during its read', async () => {
  const wrongIn = async (card, events) => {
    // Every read still open was sent after a removal event, so it gets the counts from after it. An
    // event that arrived during that read may ask for one more.
    let answered = 0;
    while (card.reads.length > 0 && answered < events.length) {
      await card.answer([...card.reads], AFTER_REMOVAL);
      answered += 1;
    }
    if (card.reads.length > 0) return 'the card sent more reads than there were events';
    const { statusBadge } = inspectLogRemoval(card);
    return statusBadge === totalOf(40)
      ? null
      : `the card kept ${JSON.stringify(statusBadge)} from before the removal, not ${JSON.stringify(totalOf(40))}`;
  };
  const wrong = [];
  for (const openRead of Object.keys(OPEN_READS)) {
    for (const events of [
      ['ServiceCountsChanged'],
      ['LogRemovalComplete'],
      ['ServiceCountsChanged', 'LogRemovalComplete']
    ]) {
      wrong.push(...(await wrongOrders(openRead, BEFORE_REMOVAL, events, wrongIn)));
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('the event a count sends itself leads to one more Log Removal read at most', async () => {
  const wrongIn = async (card) => {
    // The log did not change, so the read after the event gets the same counts and no new event.
    await card.answer([...card.reads], BEFORE_REMOVAL);
    const onTimer = await readsSentBy(card, () => card.timers.fireAll());
    if (card.reads.length > 0) {
      return `a second read followed the count's one event${onTimer.length > 0 ? ' on a timer' : ''}`;
    }
    const { queuedBadge, statusBadge } = inspectLogRemoval(card);
    return !queuedBadge && statusBadge === totalOf(1200)
      ? null
      : `the card ended on ${JSON.stringify({ queuedBadge, statusBadge })}, not its counts`;
  };
  const wrong = [];
  for (const openRead of Object.keys(OPEN_READS)) {
    // This page's read got the counts while another page stopped waiting, or stopped waiting itself.
    for (const answer of [BEFORE_REMOVAL, QUEUED]) {
      wrong.push(...(await wrongOrders(openRead, answer, ['ServiceCountsChanged'], wrongIn)));
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
