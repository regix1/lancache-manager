import assert from 'node:assert/strict';
import { quietConsole, readsSentBy } from './component-hooks.mjs';
import { mountEvents } from './reset-readers.mjs';
import { compileTree, make, ordersOf } from './transpile-module.mjs';

/**
 * The event list provider on the shipped start and end timer, with every read held until the test
 * answers it, and the orders an event change read and a start or end read can be sent and answered
 * in. Moved from `test-event-active-list-at-boundary.mjs`; `guest` was added to `openEvents` and
 * `runOrder`, and `refuse` is new.
 */

const NOW_MS = Date.UTC(2026, 11, 9, 12, 0, 0);
export const MINUTE_MS = 60_000;
export const DAY_MS = 24 * 60 * MINUTE_MS;

const eventUtils = await import(await compileTree('../src/utils/eventUtils.ts'));
const timezone = await import(await compileTree('../src/utils/timezone.ts'));

/** A guest session. The server refuses a guest's read of the full event list. */
const guestSession = {
  hasSession: true,
  authMode: 'guest',
  sessionId: 'guest-session',
  isLoading: false
};

/** Refuses the held `read`, as the server refuses a guest's list read, and settles the page. */
export const refuse = (page, read) =>
  quietConsole(async () => {
    page.reads.splice(page.reads.indexOf(read), 1);
    read.reject(new Error('Forbidden'));
    await page.settle();
  });

/** An event from `startsInMs` to `endsInMs` after the test's start time. */
export const eventBetween = (id, name, startsInMs, endsInMs) => ({
  id,
  name,
  description: '',
  startTimeUtc: new Date(NOW_MS + startsInMs).toISOString(),
  endTimeUtc: new Date(NOW_MS + endsInMs).toISOString(),
  colorIndex: 1,
  createdAtUtc: new Date(NOW_MS - DAY_MS).toISOString()
});

/**
 * The provider for a signed-in admin, or for a guest when `guest` is true, at the test's start
 * time, on the shipped start and end timer, with its first reads answered with `listed` (a guest's
 * list read refused).
 */
export const openEvents = async (t, listed, guest = false) => {
  t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: NOW_MS });
  const page = mountEvents((hooks) => ({
    useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', hooks),
    nextFutureTimestamp: eventUtils.nextFutureTimestamp,
    parseUtcDate: timezone.parseUtcDate,
    ...(guest ? { useAuth: () => guestSession } : {})
  }));
  page.drawOnce();
  for (const read of [...page.reads]) {
    if (guest && read.api === 'getEvents') await refuse(page, read);
    else
      await page.answer(
        [read],
        read.api === 'getEvents' ? listed : eventUtils.filterActiveEvents(listed, NOW_MS)
      );
  }
  return page;
};

export const idsShown = (page) => {
  const shown = page.drawOnce();
  return {
    events: shown.events.map((event) => event.id),
    activeEvents: shown.activeEvents.map((event) => event.id)
  };
};

const REFRESH_SENT = 'event change read sent';
const BOUNDARY_PASSED = 'start or end time passed';
const REFRESH_ANSWERED = 'event change read answered';
const BOUNDARY_ANSWERED = 'start or end read answered';
// Each read is answered after it was sent; the event change and the start or end come in either order.
export const ORDERS = ordersOf([
  REFRESH_SENT,
  BOUNDARY_PASSED,
  REFRESH_ANSWERED,
  BOUNDARY_ANSWERED
]).filter(
  (order) =>
    order.indexOf(REFRESH_SENT) < order.indexOf(REFRESH_ANSWERED) &&
    order.indexOf(BOUNDARY_PASSED) < order.indexOf(BOUNDARY_ANSWERED)
);

/**
 * Runs `order` on a provider that first loaded `listed`. The event change is the `push` the server sends, and a
 * boundary passes one minute in. Every read is answered with what the server held when it was sent: `serverEvents`,
 * and the ones of them active on a server clock `serverBehindMs` behind the browser's. For a `guest` the server
 * refuses every list read.
 */
export const runOrder = async (
  t,
  { listed, serverEvents, serverBehindMs, push, order, guest = false }
) => {
  const page = await openEvents(t, listed, guest);
  const serverAnswer = (read) =>
    read.api === 'getEvents'
      ? serverEvents
      : eventUtils.filterActiveEvents(serverEvents, Date.now() - serverBehindMs);
  const sends = {
    [REFRESH_SENT]: { run: () => page.socket.deliver(...push), count: 2 },
    [BOUNDARY_PASSED]: { run: () => t.mock.timers.tick(MINUTE_MS), count: 1 }
  };
  const sentBy = { [REFRESH_ANSWERED]: REFRESH_SENT, [BOUNDARY_ANSWERED]: BOUNDARY_PASSED };
  const held = {};
  const answers = new Map();
  for (const step of order) {
    if (step in sends) {
      held[step] = await readsSentBy(page, sends[step].run);
      assert.equal(held[step].length, sends[step].count, `${order.join(', ')}: ${step}`);
      for (const read of held[step]) answers.set(read, serverAnswer(read));
    } else {
      for (const read of held[sentBy[step]]) {
        if (guest && read.api === 'getEvents') await refuse(page, read);
        else await page.answer([read], answers.get(read));
      }
    }
  }
  return page;
};
