import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, featureTree } from './component-tree.mjs';

const CALENDAR = 'src/components/features/events/EventCalendar.tsx';
// Sunday to Saturday, January 6 to 12, 2030: one row of the calendar.
const WEEK = [6, 7, 8, 9, 10, 11, 12];
const eventOn = (id, day) => ({
  id,
  name: `LAN ${id}`,
  startTimeUtc: new Date(Date.UTC(2030, 0, day, 10)).toISOString(),
  endTimeUtc: new Date(Date.UTC(2030, 0, day, 14)).toISOString(),
  colorIndex: 1,
  createdAtUtc: '2026-12-01T09:00:00Z'
});
const FULL_WEEKS = {
  'one event on each day': WEEK.map((day, index) => eventOn(index + 1, day)),
  'seven events on one day': WEEK.map((_, index) => eventOn(index + 1, WEEK[3])),
  'five events on the first day, one on each of the last two': WEEK.map((_, index) =>
    eventOn(index + 1, index < 5 ? WEEK[0] : WEEK[index])
  )
};
const t = (key) => key;
const press = (element) =>
  element.props.onClick({
    stopPropagation: () => undefined,
    preventDefault: () => undefined,
    currentTarget: { focus: () => undefined }
  });

/** The ids of the events a person can open from the calendar's grid with one or two clicks. */
const openedFromGrid = async (events, eventDisplayStyle, compactMode) => {
  const { hooks, draw, unmount } = hookStore();
  const { Root: EventCalendar, draw: drawFeatures } = await featureTree(CALENDAR, 'EventCalendar', {
    React: { ...React, ...hooks },
    ...hooks,
    createPortal: (node) => node,
    useTranslation: () => ({ t }),
    useTimezone: () => ({ useLocalTimezone: false, useUtcTimezone: true }),
    useCalendarSettings: () => ({
      settings: {
        weekStartDay: 'sunday',
        hideEndedEvents: false,
        showWeekNumbers: false,
        compactMode,
        showAdjacentMonths: false,
        eventDisplayStyle,
        eventOpacity: 'transparent'
      }
    }),
    useMediaQuery: () => false,
    useActiveExpiry: () => null,
    useAnchoredPanel: ({ open }) => ({
      present: open,
      closing: false,
      position: { left: 0, top: 0 }
    })
  });
  const opened = new Set();
  const render = () =>
    draw(() =>
      drawFeatures(
        // Without a day handler, as a guest sees it: a click on a day itself only adds an event.
        EventCalendar({ events, onEventClick: (event) => opened.add(event.id) })
      )
    );
  const navigationIn = (tree) =>
    elementsIn(tree).find((element) => element.type?.name === 'CalendarNavigation');
  // Everything that takes a click, apart from the month controls above the grid.
  const clickable = (tree) => {
    const navigation = new Set(elementsIn(navigationIn(tree)));
    return elementsIn(tree).filter(
      (element) => typeof element.props.onClick === 'function' && !navigation.has(element)
    );
  };
  try {
    navigationIn(render()).props.onChange(new Date(2030, 0, 1));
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
