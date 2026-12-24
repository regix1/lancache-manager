import assert from 'node:assert/strict';
import test from 'node:test';
import { mountDateTimePicker, mountEventModal } from './event-form.mjs';

const DAY_MS = 24 * 60 * 60 * 1000;

test('editing an event whose start day already passed saves unless a new event or changed start is in the past', async () => {
  const twoDaysAgo = new Date(Date.now() - 2 * DAY_MS);
  const tomorrow = new Date(Date.now() + DAY_MS);
  const twoDaysAhead = new Date(Date.now() + 2 * DAY_MS);
  const threeDaysAhead = new Date(Date.now() + 3 * DAY_MS);

  const pastStarted = {
    id: 7,
    name: 'Ongoing LAN',
    description: '',
    startTimeUtc: twoDaysAgo.toISOString(),
    endTimeUtc: tomorrow.toISOString(),
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00Z',
    updatedAtUtc: '2026-12-02T09:00:00Z'
  };

  const edits = [];
  const editor = mountEventModal({
    event: pastStarted,
    updateEvent: async (id, request) => {
      edits.push({ id, request });
      return { status: 'saved', saved: { ...pastStarted, name: request.name } };
    }
  });
  try {
    editor.typeName('Ongoing LAN renamed');
    await editor.submit();

    assert.equal(
      editor.alerts().length,
      0,
      `editing an event that already started was rejected with: ${editor
        .alerts()
        .map((alert) => alert.props.children)
        .join(', ')}`
    );
    assert.equal(edits.length, 1, 'updateEvent was not called for an existing event');
    assert.equal(edits[0].request.name, 'Ongoing LAN renamed');
    assert.equal(edits[0].request.startTime, Math.floor(twoDaysAgo.getTime() / 1000));
    assert.equal(editor.saved.length, 1);
  } finally {
    editor.unmount();
  }

  // After a refused save where another admin moved the start forward, Put my changes back restores
  // the opened event's unchanged past start and must still save.
  const movedForward = {
    ...pastStarted,
    name: 'Moved LAN',
    startTimeUtc: twoDaysAhead.toISOString(),
    endTimeUtc: threeDaysAhead.toISOString(),
    updatedAtUtc: '2026-12-03T09:00:00Z'
  };
  const refusedEdits = [];
  const contested = mountEventModal({
    event: pastStarted,
    updateEvent: async (id, request) => {
      refusedEdits.push({ id, request });
      return refusedEdits.length === 1
        ? { status: 'stale', current: movedForward }
        : { status: 'saved', saved: { ...movedForward, name: request.name } };
    }
  });
  try {
    contested.typeName('My rename');
    await contested.submit();
    assert.equal(contested.changedAlerts().length, 1);
    contested.changedAlerts()[0].props.onPutBack();
    contested.render();

    await contested.submit();
    assert.equal(
      contested.alerts().length,
      0,
      'restoring the opened event past start after refusal was rejected'
    );
    assert.equal(refusedEdits.length, 2);
    assert.equal(refusedEdits[1].request.expectedUpdatedAtUtc, movedForward.updatedAtUtc);
    assert.equal(contested.saved.length, 1);
  } finally {
    contested.unmount();
  }

  // A new event starting in the past must remain rejected.
  const creates = [];
  const creator = mountEventModal({
    event: null,
    createEvent: async (request) => {
      creates.push(request);
    }
  });
  try {
    creator.typeName('Past new LAN');
    creator.startPicker().props.onChange(twoDaysAgo);
    creator.render();
    await creator.submit();

    assert.equal(creates.length, 0, 'new event with a past start must not be sent');
    assert.deepEqual(
      creator.alerts().map((alert) => alert.props.children),
      ['events.modal.errors.startInPast']
    );
  } finally {
    creator.unmount();
  }
});

const pastStartedEvent = () => {
  const start = new Date(Date.now() - 3 * DAY_MS);
  start.setHours(15, 30, 0, 0);
  const end = new Date(Date.now() - DAY_MS);
  end.setHours(18, 45, 0, 0);
  return {
    start,
    end,
    event: {
      id: 7,
      name: 'Ongoing LAN',
      description: '',
      startTimeUtc: start.toISOString(),
      endTimeUtc: end.toISOString(),
      colorIndex: 1,
      createdAtUtc: '2026-12-01T09:00:00Z',
      updatedAtUtc: '2026-12-02T09:00:00Z'
    }
  };
};

test('applying the event start or end picker without a change keeps an earlier date and time', () => {
  const failures = [];
  for (const kind of ['start', 'end']) {
    const { start, end, event } = pastStartedEvent();
    const expected = kind === 'start' ? start : end;
    const editor = mountEventModal({ event });
    const getPicker = () => (kind === 'start' ? editor.startPicker() : editor.endPicker());
    const picker = mountDateTimePicker(() => getPicker().props);
    try {
      picker.clickApply();
      editor.render();
      const chosen = getPicker().props.value;
      if (chosen.getTime() !== expected.getTime()) {
        failures.push(`${kind}: expected ${expected.toISOString()}, got ${chosen.toISOString()}`);
      }
    } finally {
      picker.unmount();
      editor.unmount();
    }
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});

test('picking a new hour on an earlier event day keeps that day', () => {
  const failures = [];
  for (const kind of ['start', 'end']) {
    const { start, end, event } = pastStartedEvent();
    const base = kind === 'start' ? start : end;
    const nextHour = kind === 'start' ? 17 : 20;
    const expected = new Date(base);
    expected.setHours(nextHour, base.getMinutes(), 0, 0);
    const editor = mountEventModal({ event });
    const getPicker = () => (kind === 'start' ? editor.startPicker() : editor.endPicker());
    const picker = mountDateTimePicker(() => getPicker().props);
    try {
      picker.hourDropdown().props.onChange(String(nextHour));
      picker.render();
      picker.clickApply();
      editor.render();
      const chosen = getPicker().props.value;
      if (chosen.getTime() !== expected.getTime()) {
        failures.push(`${kind}: expected ${expected.toISOString()}, got ${chosen.toISOString()}`);
      }
    } finally {
      picker.unmount();
      editor.unmount();
    }
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});

test('days before today remain disabled in the event date pickers', () => {
  const todayStart = new Date();
  todayStart.setHours(0, 0, 0, 0);

  // Check a new event picker: navigate back one month if today is the 1st of the month.
  const creator = mountEventModal({ event: null });
  const newPicker = mountDateTimePicker(() => creator.startPicker().props);
  try {
    const initial = creator.startPicker().props.value;
    const yesterday = new Date(todayStart.getTime() - DAY_MS);
    if (yesterday.getMonth() !== todayStart.getMonth()) {
      newPicker
        .monthNav()
        .props.onChange(new Date(yesterday.getFullYear(), yesterday.getMonth(), 1));
      newPicker.render();
    }
    const yesterdayButton = newPicker
      .dayButtons()
      .find((el) => el.props.children[0] === yesterday.getDate());
    assert.ok(yesterdayButton, 'yesterday button was not drawn on new event picker');
    assert.equal(yesterdayButton.props.disabled, true, 'yesterday must be disabled');
    yesterdayButton.props.onClick();
    newPicker.render();
    newPicker.clickApply();
    creator.render();
    assert.equal(
      creator.startPicker().props.value.getTime(),
      initial.getTime(),
      'clicking disabled yesterday must not change a new event start date'
    );
  } finally {
    newPicker.unmount();
    creator.unmount();
  }

  // Check the past-started event pickers: every day before today shown on the calendar is disabled.
  for (const kind of ['start', 'end']) {
    const { start, end, event } = pastStartedEvent();
    const expected = kind === 'start' ? start : end;
    const editor = mountEventModal({ event });
    const getPicker = () => (kind === 'start' ? editor.startPicker() : editor.endPicker());
    const picker = mountDateTimePicker(() => getPicker().props);
    try {
      const shownMonth = picker.monthNav().props.currentMonth;
      const pastButtons = picker.dayButtons().filter((el) => {
        const dayDate = new Date(
          shownMonth.getFullYear(),
          shownMonth.getMonth(),
          el.props.children[0]
        );
        return dayDate < todayStart;
      });
      assert.ok(pastButtons.length > 0, `${kind}: no past days found in calendar`);
      for (const button of pastButtons) {
        assert.equal(
          button.props.disabled,
          true,
          `${kind}: day ${button.props.children[0]} before today must be disabled`
        );
        button.props.onClick();
      }
      picker.render();
      assert.equal(
        getPicker().props.value.getTime(),
        expected.getTime(),
        `${kind}: clicking disabled past days must not emit a new date`
      );
    } finally {
      picker.unmount();
      editor.unmount();
    }
  }
});
