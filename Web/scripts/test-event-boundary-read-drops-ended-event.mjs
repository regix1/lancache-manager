import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole } from './component-hooks.mjs';
import { mountEvents } from './reset-readers.mjs';
import { compileTree, make, ordersOf } from './transpile-module.mjs';

/**
 * The active-event banner and the dashboard's event filter read `activeEvents` from the event list provider. When an
 * event's end time passes on the browser's clock, the provider reads the active events again. That answer can still
 * list the event that just ended: the server judges "active" on its own clock, which can be behind the browser's, and
 * the event list read that an event change started a moment before the end answers with the list from before it. The
 * provider must not keep the ended event as active, whatever order those answers land in, because nothing reads the
 * list again until another event change or a reconnect. The event list read still carries the change that sent it
 * (here a rename), so the provider must show that change whichever of the two reads answers last.
 */

const STARTED_MS = Date.UTC(2026, 11, 9, 12, 0, 0);
const ENDS_IN_MS = 60_000;

const eventUtils = await import(await compileTree('../src/utils/eventUtils.ts'));
const timezone = await import(await compileTree('../src/utils/timezone.ts'));

const endingSoon = {
  id: 7,
  name: 'LAN party',
  description: '',
  startTimeUtc: new Date(STARTED_MS - 60_000).toISOString(),
  endTimeUtc: new Date(STARTED_MS + ENDS_IN_MS).toISOString(),
  colorIndex: 1,
  createdAtUtc: new Date(STARTED_MS - 120_000).toISOString()
};

/** The same event after the change that sends the event list read renamed it. */
const renamed = { ...endingSoon, name: 'LAN party, renamed' };

/** What the server answers for the active events once the event has ended on the browser's clock. */
const SERVER_CLOCKS = {
  'the server clock is behind the browser': [endingSoon],
  'the server clock agrees with the browser': []
};
const REFRESH_ANSWERED = 'event list read answered';
const BOUNDARY_ANSWERED = 'end-time read answered';
// No event change before the end, or one whose read was sent before the end, answered in each order.
const CASES = [[BOUNDARY_ANSWERED], ...ordersOf([REFRESH_ANSWERED, BOUNDARY_ANSWERED])];

test('an event that ended on the browser clock does not stay active after the end-time read, and the list shows the change read beside it', async (t) => {
  const wrong = [];
  for (const [clock, serverActive] of Object.entries(SERVER_CLOCKS)) {
    for (const order of CASES) {
      t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: STARTED_MS });
      // The shipped end-time timer, on the provider's own hooks.
      const page = mountEvents((hooks) => ({
        useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', hooks),
        nextFutureTimestamp: eventUtils.nextFutureTimestamp,
        parseUtcDate: timezone.parseUtcDate
      }));
      /** Answers each held read in `reads` with `rows`. */
      const answer = async (reads, rows) => {
        for (const read of reads) {
          page.reads.splice(page.reads.indexOf(read), 1);
          read.resolve(rows);
        }
        await page.settle();
      };
      try {
        page.drawOnce();
        await answer([...page.reads], [endingSoon]);
        assert.deepEqual(
          page.drawOnce().activeEvents.map((event) => event.id),
          [endingSoon.id],
          'the event shows as active before its end'
        );

        let refresh = [];
        if (order.includes(REFRESH_ANSWERED)) {
          // An event change a moment before the end (a rename) reads the list, which answers with
          // the renamed event still active.
          page.socket.deliver('EventUpdated', renamed);
          await page.settle();
          refresh = [...page.reads];
        }
        t.mock.timers.tick(ENDS_IN_MS);
        await page.settle();
        const boundary = page.reads.filter((read) => !refresh.includes(read));
        assert.equal(boundary.length, 1, `${clock}: the end time sends one read`);

        for (const step of order) {
          if (step === REFRESH_ANSWERED) await answer(refresh, [renamed]);
          else await answer(boundary, serverActive);
        }
        const shown = await quietConsole(async () => page.drawOnce());
        const active = shown.activeEvents.map((event) => event.id);
        if (active.includes(endingSoon.id))
          wrong.push(
            `${clock}, ${order.join(', then ')}: the event ended on the browser clock but still shows as active`
          );
        if (
          order.includes(REFRESH_ANSWERED) &&
          !shown.events.some((event) => event.name === renamed.name)
        )
          wrong.push(
            `${clock}, ${order.join(', then ')}: the event list read's rename is not shown`
          );
      } finally {
        page.unmount();
        t.mock.timers.reset();
      }
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

/**
 * Draws the shipped hook for an end `endsInMs` away, again after every state write, as React does.
 * `drawTakesMs` passes on the clock between the first draw and its effect.
 */
const drawExpiry = (t, endsInMs, drawTakesMs) => {
  t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: STARTED_MS });
  const store = hookStore();
  let writes = 0;
  const useActiveExpiry = make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', {
    ...store.hooks,
    useState: (initial) => {
      const [value, set] = store.hooks.useState(initial);
      return [
        value,
        (next) => {
          writes += 1;
          set(next);
        }
      ];
    }
  });
  const end = new Date(STARTED_MS + endsInMs).toISOString();
  const shown = [];
  try {
    do {
      const first = shown.length === 0;
      store.draw(() => {
        shown.push(useActiveExpiry(end, true));
        if (first) t.mock.timers.tick(drawTakesMs);
      });
    } while (writes >= shown.length && shown.length < 10);
    return { shown, end };
  } finally {
    store.unmount();
    t.mock.timers.reset();
  }
};

test('an end that passes between the draw and its effect is drawn as ended without another event', (t) => {
  const { shown, end } = drawExpiry(t, 5, 10);
  assert.deepEqual(shown, [end, null]);
});

test('an end that already passed is not drawn again and again', (t) => {
  assert.deepEqual(drawExpiry(t, -1000, 10).shown, [null]);
});
