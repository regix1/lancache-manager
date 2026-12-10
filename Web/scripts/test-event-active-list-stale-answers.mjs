import assert from 'node:assert/strict';
import test from 'node:test';
import { readsSentBy } from './component-hooks.mjs';
import {
  DAY_MS,
  MINUTE_MS,
  ORDERS,
  eventBetween,
  idsShown,
  openEvents,
  refuse,
  runOrder
} from './event-boundary.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The active-event frame shows `activeEvents` from the event list provider. A guest's read of the full event list is
 * refused, so the frame follows only the active-events answers, and an administrator whose list read fails keeps the
 * last list on screen beside the failure box. Either way the frame must show the events running now: an answer read
 * before an event started or before one was deleted must not decide what shows after it.
 */

test('a guest still sees the event that started while an older event change read was out', async (t) => {
  // One event ends a minute in, and the next one starts at that moment.
  const ending = eventBetween(7, 'LAN party', -MINUTE_MS, MINUTE_MS);
  const starting = eventBetween(8, 'Speedrun hour', MINUTE_MS, DAY_MS);
  assert.ok(ORDERS.length > 0, 'no order was checked');
  const wrong = [];
  for (const order of ORDERS) {
    // An admin edits the next event; the server pushes the change to the guest's window.
    const page = await runOrder(t, {
      listed: [ending, starting],
      serverEvents: [ending, starting],
      serverBehindMs: 0,
      push: ['EventUpdated', starting],
      order,
      guest: true
    });
    try {
      const shown = idsShown(page);
      if (!shown.activeEvents.includes(starting.id))
        wrong.push(
          `${order.join(', then ')}: the event that started is not shown as active (active ${JSON.stringify(shown.activeEvents)})`
        );
    } finally {
      page.unmount();
      t.mock.timers.reset();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

/** The two reads an event change sends, by the name each is reported under. */
const READ_NAMES = { getEvents: 'event list read', getActiveEvents: 'active events read' };

test('an event deleted while one half of the refresh fails leaves the active events', async (t) => {
  const deleted = eventBetween(7, 'LAN party', -MINUTE_MS, DAY_MS);
  const orders = ordersOf(Object.keys(READ_NAMES));
  assert.ok(orders.length > 0, 'no order was checked');
  const wrong = [];
  // Either half can fail while the other answers without the deleted event; each answers first.
  for (const failing of Object.keys(READ_NAMES)) {
    for (const order of orders) {
      const label = order
        .map((api) => `${READ_NAMES[api]} ${api === failing ? 'failed' : 'answered'}`)
        .join(', then ');
      const page = await openEvents(t, [deleted]);
      try {
        assert.ok(
          idsShown(page).activeEvents.includes(deleted.id),
          'the event is not active at first'
        );
        // Another admin deletes the event; the server pushes the delete and no longer holds it.
        const sent = await readsSentBy(page, () =>
          page.socket.deliver('EventDeleted', { id: deleted.id })
        );
        assert.equal(sent.length, 2, `${label}: the delete reads both lists`);
        for (const api of order) {
          const read = sent.find((held) => held.api === api);
          if (api === failing) await refuse(page, read);
          else await page.answer([read], []);
        }
        const shown = page.drawOnce();
        if (shown.activeEvents.some((event) => event.id === deleted.id))
          wrong.push(
            `${label}: the deleted event still shows as active beside the error ${JSON.stringify(shown.error)}`
          );
        if (shown.error === null) wrong.push(`${label}: the failed read left no error on screen`);
      } finally {
        page.unmount();
        t.mock.timers.reset();
      }
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
