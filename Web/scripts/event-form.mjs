import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import {
  buttonLabeled,
  elementsIn,
  featureTree,
  inert,
  ofType,
  passThrough,
  withStubs
} from './component-tree.mjs';
import {
  ApiError,
  failedAttempt,
  isErrorWithoutReason,
  isTimeoutError,
  isUnansweredError
} from './failure-attempt.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/** The shipped event dialog, its date picker and the calendar, each mounted by hand on its own hook store. */

const CALENDAR_FILE = 'src/components/features/events/EventCalendar.tsx';
const MODAL_FILE = 'src/components/features/events/EventModal.tsx';
const PICKER_FILE = 'src/components/common/DateTimePicker.tsx';
const MONTH_NAMES = [
  'Jan',
  'Feb',
  'Mar',
  'Apr',
  'May',
  'Jun',
  'Jul',
  'Aug',
  'Sep',
  'Oct',
  'Nov',
  'Dec'
];
const WEEK_DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
const { getDaysInMonth, getFirstDayOfMonth } = await import(
  await compileToUrl('../src/utils/calendar.ts')
);

/** The event the server stores from `request`. */
export const eventFrom = (id, request) => ({
  id,
  name: request.name,
  description: request.description,
  startTimeUtc: new Date(request.startTime * 1000).toISOString(),
  endTimeUtc: new Date(request.endTime * 1000).toISOString(),
  colorIndex: request.colorIndex,
  createdAtUtc: '2026-12-01T09:00:00Z'
});

export const mountEventModal = ({
  event,
  createEvent,
  updateEvent,
  getEvents = async () => []
}) => {
  const { hooks, draw, unmount } = hookStore();
  const saved = [];
  const closed = [];
  const ChangedElsewhereAlert = make(
    'src/components/common/ChangedElsewhereAlert.tsx',
    'ChangedElsewhereAlert',
    {
      React: { ...React, ...hooks },
      Alert: inert('Alert'),
      Button: inert('Button'),
      useTranslation: () => ({ t: (key) => key })
    }
  );
  const useRefusedSave = make('src/hooks/useRefusedSave.ts', 'useRefusedSave', {
    ...hooks,
    ApiError
  });
  const EventModal = make(
    MODAL_FILE,
    'EventModal',
    withStubs(MODAL_FILE, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useEvents: () => ({
        events: [],
        createEvent: createEvent ?? (async () => undefined),
        updateEvent: updateEvent ?? (async () => ({ status: 'saved', saved: event })),
        deleteEvent: async () => undefined
      }),
      ApiService: { getEvents },
      SAVE_TIMEOUT_MS: 30_000,
      ownCreateIn: make('src/utils/ownCreate.ts', 'ownCreateIn', {}),
      useReaderClock: () => ({}),
      useRefusedSave,
      useTimeFilter: () => ({
        setTimeRange: () => undefined,
        setSelectedEventIds: () => undefined
      }),
      ChangedElsewhereAlert,
      ModalScrollLayout: ({ children, actions }) =>
        React.createElement('div', null, children, actions),
      FormField: passThrough,
      noAutofill: {},
      formatTimestamp: (date) => String(date),
      getEventColorVar: (index) => `color-${index}`,
      getErrorMessage: (error) => error.message,
      isErrorWithoutReason,
      isTimeoutError,
      isUnansweredError,
      failedAttempt,
      APP_EVENTS: { NAVIGATE_TO_TAB: 'navigate-to-tab' }
    })
  );
  const props = {
    opened: true,
    event,
    readOnly: false,
    onClose: () => closed.push(true),
    onSave: () => saved.push(true)
  };
  let tree;
  let drawn = [];
  const render = () => {
    tree = draw(() => EventModal(props));
    drawn = elementsIn(tree, {});
  };
  const submit = async () => {
    const form = drawn.find((el) => el.type === 'form');
    assert.ok(form, 'form was not drawn');
    await form.props.onSubmit({ preventDefault: () => undefined });
    await turns(4);
    render();
  };
  // `t` hands back the i18n key, so a picker's title is its key.
  const pickerByKey = (key) => {
    const pickers = new Map(ofType(tree, 'DateTimePicker').map((el) => [el.props.title, el]));
    const picker = pickers.get(key);
    assert.ok(picker, `${key} DateTimePicker was not drawn`);
    return picker;
  };
  render();
  return {
    saved,
    closed,
    unmount,
    render,
    submit,
    typeName: (value) => {
      const input = drawn.find((el) => el.type === 'input');
      assert.ok(input, 'name input was not drawn');
      input.props.onChange({ target: { value } });
      render();
    },
    startPicker: () => pickerByKey('events.modal.selectStartDateTime'),
    endPicker: () => pickerByKey('events.modal.selectEndDateTime'),
    alerts: () => ofType(tree, 'Alert'),
    changedAlerts: () => drawn.filter((el) => el.type === ChangedElsewhereAlert)
  };
};

/** The calendar in the UTC zone with `props`; `render` draws it once and returns its tree. */
export const mountCalendar = async (props, eventDisplayStyle = 'spanning', compactMode = false) => {
  const { hooks, draw, unmount } = hookStore();
  const { Root: EventCalendar, draw: drawFeatures } = await featureTree(
    CALENDAR_FILE,
    'EventCalendar',
    {
      React: { ...React, ...hooks },
      ...hooks,
      createPortal: (node) => node,
      useTranslation: () => ({ t: (key) => key }),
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
    }
  );
  return { render: () => draw(() => drawFeatures(EventCalendar(props))), unmount };
};

export const mountDateTimePicker = (getProps, use24HourFormat = true) => {
  const { hooks, draw, unmount } = hookStore();
  const DateTimePicker = make(
    PICKER_FILE,
    'DateTimePicker',
    withStubs(PICKER_FILE, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({
        t: (key) =>
          key === 'common.dateTimePicker.months'
            ? MONTH_NAMES
            : key === 'common.dateTimePicker.weekDays'
              ? WEEK_DAYS
              : key
      }),
      useTimezone: () => ({ use24HourFormat }),
      getDaysInMonth,
      getFirstDayOfMonth,
      formatTimestamp: (date) => String(date),
      Modal: passThrough,
      ModalScrollLayout: ({ children, actions }) =>
        React.createElement('div', null, children, actions)
    })
  );
  let tree;
  let drawn = [];
  const render = () => {
    tree = draw(() => DateTimePicker(getProps()));
    drawn = elementsIn(tree);
  };
  render();
  const dayButtons = () =>
    drawn.filter((el) => el.type === 'button' && typeof el.props.children?.[0] === 'number');
  return {
    unmount,
    render,
    dayButtons,
    monthNav: () => {
      const [nav] = ofType(tree, 'CalendarNavigation');
      assert.ok(nav, 'CalendarNavigation was not drawn');
      return nav;
    },
    hourDropdown: () => {
      const [dropdown] = ofType(tree, 'EnhancedDropdown');
      assert.ok(dropdown, 'hour EnhancedDropdown was not drawn');
      return dropdown;
    },
    minuteDropdown: () => {
      const [, dropdown] = ofType(tree, 'EnhancedDropdown');
      assert.ok(dropdown, 'minute EnhancedDropdown was not drawn');
      return dropdown;
    },
    periodControl: () => {
      const [control] = ofType(tree, 'SegmentedControl');
      assert.ok(control, 'AM/PM SegmentedControl was not drawn');
      return control;
    },
    /** The text after the "Selected" label. */
    selectedLine: () => {
      const label = drawn.findIndex(
        (el) => el.type === 'span' && el.props.children === 'common.dateTimePicker.selectedLabel'
      );
      assert.ok(label >= 0, 'the Selected label was not drawn');
      return drawn[label + 1].props.children;
    },
    clickApply: () => {
      const apply = buttonLabeled(tree, 'common.apply');
      assert.ok(apply, 'Apply button was not drawn');
      apply.props.onClick();
      render();
    }
  };
};
