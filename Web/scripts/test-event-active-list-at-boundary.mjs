import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, readsSentBy } from './component-hooks.mjs';
import {
  DAY_MS,
  MINUTE_MS,
  ORDERS,
  eventBetween,
  idsShown,
  openEvents,
  runOrder
} from './event-boundary.mjs';

/**
 * The event picker shows `events`, and the active-event frame and the dashboard's event filter show `activeEvents`,
 * both from the event list provider. When an event's start or end passes on the browser's clock the provider reads
 * the active events again, and an event change (a push from another admin, or this browser's own create, edit or
 * delete) reads both lists. Whatever order those reads are sent and answered in, and whether the start or end read
 * answers at all, the provider must end on the lists the server and the browser's clock agree on, because nothing
 * reads them again until the next event change, reconnect or reload.
 */

test('an event deleted while the end-time read is out leaves the list and the active events', async (t) => {
  const deleted = eventBetween(7, 'LAN party', -MINUTE_MS, DAY_MS);
  const ending = eventBetween(8, 'Speedrun hour', -MINUTE_MS, MINUTE_MS);
  assert.ok(ORDERS.length > 0, 'no order was checked');
  const wrong = [];
  for (const order of ORDERS) {
    // Another admin deletes the LAN party; the server pushes the delete and holds only the other event.
    const page = await runOrder(t, {
      listed: [deleted, ending],
      serverEvents: [ending],
      serverBehindMs: 0,
      push: ['EventDeleted', { id: deleted.id }],
      order
    });
    try {
      const shown = idsShown(page);
      if (shown.events.includes(deleted.id) || shown.activeEvents.includes(deleted.id))
        wrong.push(
          `${order.join(', then ')}: the deleted event is still shown (events ${JSON.stringify(shown.events)}, active ${JSON.stringify(shown.activeEvents)})`
        );
    } finally {
      page.unmount();
      t.mock.timers.reset();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a failed read at a start or end time still moves the event in or out of the active events', async (t) => {
  const CASES = [
    {
      name: 'an event ends and the end-time read fails',
      event: eventBetween(7, 'LAN party', -MINUTE_MS, MINUTE_MS),
      activeAfter: false
    },
    {
      name: 'an event starts and the start-time read fails',
      event: eventBetween(7, 'LAN party', MINUTE_MS, DAY_MS),
      activeAfter: true
    }
  ];
  const wrong = [];
  for (const { name, event, activeAfter } of CASES) {
    const page = await openEvents(t, [event]);
    try {
      assert.equal(
        idsShown(page).activeEvents.includes(event.id),
        !activeAfter,
        `${name}: the event's state before the boundary`
      );
      const sent = await readsSentBy(page, () => t.mock.timers.tick(MINUTE_MS));
      assert.equal(sent.length, 1, `${name}: the boundary sends one read`);
      await quietConsole(async () => {
        page.reads.splice(page.reads.indexOf(sent[0]), 1);
        sent[0].reject(new TypeError('Failed to fetch'));
        await page.settle();
      });
      if (idsShown(page).activeEvents.includes(event.id) !== activeAfter)
        wrong.push(
          activeAfter
            ? `${name}: the event started on the browser clock but is not shown as active`
            : `${name}: the event ended on the browser clock but still shows as active`
        );
    } finally {
      page.unmount();
      t.mock.timers.reset();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('an event change read just after a start keeps the started event active while the server clock is behind', async (t) => {
  const starting = eventBetween(7, 'LAN party', MINUTE_MS, DAY_MS);
  assert.ok(ORDERS.length > 0, 'no order was checked');
  const wrong = [];
  for (const order of ORDERS) {
    // The server clock is five seconds behind the browser's, so it does not yet count the event as started.
    const page = await runOrder(t, {
      listed: [starting],
      serverEvents: [starting],
      serverBehindMs: 5_000,
      push: ['EventUpdated', starting],
      order
    });
    try {
      if (!idsShown(page).activeEvents.includes(starting.id))
        wrong.push(
          `${order.join(', then ')}: the event started on the browser clock but is not shown as active`
        );
    } finally {
      page.unmount();
      t.mock.timers.reset();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
