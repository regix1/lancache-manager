import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, ofType, textsIn, withClass } from './component-tree.mjs';
import { mountCalendar } from './event-form.mjs';
import { eventRow } from './live-refetch-harness.mjs';
import { answers, openTab, waitGone } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// Sunday to Saturday, January 6 to 12, 2030: one row of the calendar.
const WEEK = [6, 7, 8, 9, 10, 11, 12];
const eventOn = (id, day) =>
  eventRow(
    id,
    `LAN ${id}`,
    new Date(Date.UTC(2030, 0, day, 10)).toISOString(),
    new Date(Date.UTC(2030, 0, day, 14)).toISOString()
  );
const FULL_WEEKS = {
  'one event on each day': WEEK.map((day, index) => eventOn(index + 1, day)),
  'seven events on one day': WEEK.map((_, index) => eventOn(index + 1, WEEK[3])),
  'five events on the first day, one on each of the last two': WEEK.map((_, index) =>
    eventOn(index + 1, index < 5 ? WEEK[0] : WEEK[index])
  )
};
const press = (element) =>
  element.props.onClick({
    stopPropagation: () => undefined,
    preventDefault: () => undefined,
    currentTarget: { focus: () => undefined }
  });

/** The ids of the events a person can open from the calendar's grid with one or two clicks. */
const openedFromGrid = async (events, eventDisplayStyle, compactMode) => {
  const opened = new Set();
  // Without a day handler, as a guest sees it: a click on a day itself only adds an event.
  const { render, unmount } = await mountCalendar(
    { events, onEventClick: (event) => opened.add(event.id) },
    eventDisplayStyle,
    compactMode
  );
  // Everything that takes a click, apart from the month controls above the grid.
  const clickable = (tree) => {
    const navigation = new Set(elementsIn(ofType(tree, 'CalendarNavigation')[0]));
    return elementsIn(tree).filter(
      (element) => typeof element.props.onClick === 'function' && !navigation.has(element)
    );
  };
  try {
    ofType(render(), 'CalendarNavigation')[0].props.onChange(new Date(2030, 0, 1));
    for (const first of clickable(render())) {
      press(first);
      for (const second of clickable(render())) press(second);
    }
    return opened;
  } finally {
    unmount();
  }
};

test('every event of a full week can be opened from the calendar', async (t) => {
  const page = globalThis.document;
  globalThis.document = {
    body: {},
    addEventListener: () => undefined,
    removeEventListener: () => undefined
  };
  t.after(() => {
    globalThis.document = page;
  });
  const unreachable = [];
  for (const [week, events] of Object.entries(FULL_WEEKS)) {
    for (const style of ['spanning', 'daily']) {
      for (const compact of [false, true]) {
        const opened = await openedFromGrid(events, style, compact);
        assert.ok(opened.size > 0, `${week}: no event opened at all`);
        const missing = events.filter((event) => !opened.has(event.id));
        if (missing.length > 0)
          unreachable.push(
            `${week}, ${style}${compact ? ', compact' : ''}: ${missing.map((event) => `${event.name} on January ${new Date(event.startTimeUtc).getUTCDate()}`).join(', ')}`
          );
      }
    }
  }
  assert.deepEqual(unreachable, [], 'the calendar has no way to open these events');
});

test('a second click on the count of a day closes its list, and another count opens its own', async (t) => {
  const pressed = new Set();
  const page = globalThis.document;
  globalThis.document = {
    body: {},
    addEventListener: (_name, handler) => pressed.add(handler),
    removeEventListener: (_name, handler) => pressed.delete(handler)
  };
  t.after(() => {
    globalThis.document = page;
  });
  const days = [WEEK[1], WEEK[4]];
  const events = days.flatMap((day, index) =>
    [1, 2, 3, 4, 5, 6].map((id) => eventOn(index * 10 + id, day))
  );
  // The button of each count, as the page holds it.
  const buttons = days.map(() => {
    const button = { focus: () => undefined };
    button.contains = (target) => target === button;
    return button;
  });

  for (const pointer of [true, false]) {
    const { render, unmount } = await mountCalendar({ events, onEventClick: () => undefined });
    /** Clicks a count, with the press before it that a mouse or a finger sends; returns the open day. */
    const click = (index) => {
      for (const list of withClass(render(), 'calendar-day-popover'))
        list.props.ref.current = { contains: () => false };
      if (pointer) for (const handler of [...pressed]) handler({ target: buttons[index] });
      withClass(render(), 'calendar-day-count')[index].props.onClick({
        stopPropagation: () => undefined,
        currentTarget: buttons[index]
      });
      const [list] = withClass(render(), 'calendar-day-popover');
      return list
        ? elementsIn(list).find(({ props }) => days.includes(props.children)).props.children
        : null;
    };
    ofType(render(), 'CalendarNavigation')[0].props.onChange(new Date(2030, 0, 1));
    const how = pointer ? 'mouse or touch' : 'keyboard';
    assert.equal(click(0), days[0], `${how}: the first click opens the list`);
    assert.equal(click(0), null, `${how}: the second click closes it`);
    assert.equal(click(0), days[0], `${how}: the third click opens it again`);
    assert.equal(click(1), days[1], `${how}: the count of another day opens that day`);
    unmount();
  }
});

test('the ring of today, the first month and Today follow the zone the events are drawn in', async (t) => {
  const page = globalThis.document;
  globalThis.document = {
    body: {},
    addEventListener: () => undefined,
    removeEventListener: () => undefined
  };
  const zone = process.env.TZ;
  t.after(() => {
    globalThis.document = page;
    if (zone === undefined) delete process.env.TZ;
    else process.env.TZ = zone;
  });
  // The calendar draws UTC days. `open` is the first day of the shown month that can be clicked,
  // which stays with the browser's own date; null when the whole month is gone for the browser.
  const cases = [
    { zone: 'Pacific/Kiritimati', now: Date.UTC(2030, 0, 15, 20), month: 0, day: 15, open: 16 },
    { zone: 'Pacific/Pago_Pago', now: Date.UTC(2030, 0, 16, 5), month: 0, day: 16, open: 15 },
    { zone: 'Pacific/Kiritimati', now: Date.UTC(2030, 0, 31, 20), month: 0, day: 31, open: null },
    { zone: 'Pacific/Pago_Pago', now: Date.UTC(2030, 1, 1, 5), month: 1, day: 1, open: 1 }
  ];
  for (const { zone: browserZone, now, month, day, open } of cases) {
    process.env.TZ = browserZone;
    t.mock.timers.enable({ apis: ['Date'], now });
    const running = eventRow(
      1,
      'LAN',
      new Date(now - 60_000).toISOString(),
      new Date(now + 60_000).toISOString()
    );
    const { render, unmount } = await mountCalendar({
      events: [running],
      onEventClick: () => undefined,
      onDayClick: () => undefined
    });
    const name = `${browserZone}, ${new Date(now).toISOString()}`;
    const shownMonth = () =>
      ofType(render(), 'CalendarNavigation')[0].props.currentMonth.getMonth();
    const ring = () =>
      withClass(render(), 'calendar-day-number--today').map(({ props }) => props.children);
    const dayOf = (cell) => withClass(cell, 'calendar-day-number')[0].props.children;

    assert.equal(shownMonth(), month, `${name}: the month the calendar opens on`);
    assert.deepEqual(ring(), [day], `${name}: the day with the ring`);
    const clickable = withClass(render(), 'calendar-day').filter(({ props }) => props.onClick);
    assert.equal(
      clickable.length > 0 ? dayOf(clickable[0]) : null,
      open,
      `${name}: the first day that can be clicked`
    );

    const todayButton = () =>
      elementsIn(render()).find(
        (element) =>
          element.type?.name === 'Button' && textsIn(element).includes('events.calendar.today')
      );
    assert.equal(todayButton(), undefined, `${name}: Today is offered on the month of today`);
    ofType(render(), 'CalendarNavigation')[0].props.onChange(new Date(2030, 6, 1));
    todayButton().props.onClick();
    assert.equal(shownMonth(), month, `${name}: the month Today leads to`);
    unmount();
    t.mock.timers.reset();
  }
});

// Needs a build and `PLAYWRIGHT_PATH`: only a page shows what lies over the count.
browserTest('the open list of a day never covers the count that closes it', async (browser) => {
  const today = new Date();
  const year = today.getUTCFullYear();
  const month = today.getUTCMonth();
  // One day high in the grid and one low, where the list has no room below its row.
  const days = [10, new Date(Date.UTC(year, month + 1, 0)).getUTCDate()];
  const events = days.flatMap((day, index) =>
    [1, 2, 3, 4, 5, 6].map((id) =>
      eventRow(
        index * 10 + id,
        `LAN ${id}`,
        new Date(Date.UTC(year, month, day, 10)).toISOString(),
        new Date(Date.UTC(year, month, day, 14)).toISOString()
      )
    )
  );
  for (const width of [1440, 390]) {
    const { context, page } = await openTab(browser, {
      width,
      language: 'en',
      route: server({ ...answers(), '/api/events': events, '/api/events/active': [] }),
      tab: 'events',
      shown: 'button.calendar-day-count'
    });
    try {
      for (const [index, day] of days.entries()) {
        const count = page.locator('button.calendar-day-count').nth(index);
        await count.scrollIntoViewIfNeeded();
        const { x, y, width: across, height } = await count.boundingBox();
        const click = () => page.mouse.click(x + across / 2, y + height / 2);
        await click();
        await page.locator('.calendar-day-popover').waitFor();
        await page.evaluate(settle);
        assert.equal(
          await count.evaluate((button) => {
            const box = button.getBoundingClientRect();
            return button.contains(
              globalThis.document.elementFromPoint(
                box.left + box.width / 2,
                box.top + box.height / 2
              )
            );
          }),
          true,
          `${width} px, day ${day}: the list lies over its count`
        );
        await click();
        await waitGone(page, '.calendar-day-popover');
        assert.equal(
          await page.locator('.calendar-day-popover').count(),
          0,
          `${width} px, day ${day}: the second click leaves the list open`
        );
      }
    } finally {
      await context.close();
    }
  }
});
