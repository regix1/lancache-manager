import assert from 'node:assert/strict';
import test from 'node:test';
import { mountDateTimePicker } from './event-form.mjs';

// The start of the event, which the end picker takes as its earliest time.
const FLOOR = new Date(2030, 0, 10, 20, 30);
const onDay = (day, hour, minute) => new Date(2030, 0, day, hour, minute);
const timeOf = (date) =>
  `${String(date.getHours()).padStart(2, '0')}:${String(date.getMinutes()).padStart(2, '0')}`;

const pickDay = (picker) =>
  picker
    .dayButtons()
    .find((button) => button.props.children[0] === FLOOR.getDate())
    .props.onClick();
const pickOption = (dropdown, value) => {
  const option = dropdown.props.options.find((one) => one.value === value);
  assert.equal(option.disabled, false, `${value} cannot be picked, so this case proves nothing`);
  dropdown.props.onChange(value);
};

// Each control of the picker, used so that the day and time together land before the floor.
const CLICKS = [
  { control: 'day', opened: onDay(11, 9, 0), use24Hour: true, click: pickDay },
  { control: 'day', opened: onDay(11, 9, 0), use24Hour: false, click: pickDay },
  {
    control: 'hour',
    opened: onDay(10, 21, 15),
    use24Hour: true,
    click: (picker) => pickOption(picker.hourDropdown(), '20')
  },
  {
    control: 'hour',
    opened: onDay(10, 21, 15),
    use24Hour: false,
    click: (picker) => pickOption(picker.hourDropdown(), '8')
  },
  {
    control: 'minute',
    opened: onDay(10, 9, 0),
    use24Hour: true,
    click: (picker) => pickOption(picker.minuteDropdown(), '15')
  },
  {
    control: 'minute',
    opened: onDay(10, 9, 0),
    use24Hour: false,
    click: (picker) => pickOption(picker.minuteDropdown(), '15')
  },
  {
    control: 'AM/PM',
    opened: onDay(10, 21, 0),
    use24Hour: false,
    click: (picker) => picker.periodControl().props.onChange('AM')
  }
];

/** A shown time on the 24-hour clock; `period` is unset when the picker shows that clock already. */
const on24Hours = (hour, minute, period) => {
  const hour24 = period ? (Number(hour) % 12) + (period === 'pm' ? 12 : 0) : Number(hour);
  return `${String(hour24).padStart(2, '0')}:${String(minute).padStart(2, '0')}`;
};

const lineTime = (picker) => {
  const line = picker.selectedLine();
  const shown = line.match(/ (\d\d):(\d\d)(?: common\.dateTimePicker\.(am|pm))?$/);
  assert.ok(shown, `no time in the Selected line: ${line}`);
  return on24Hours(...shown.slice(1));
};

const boxesTime = (picker, use24Hour) =>
  on24Hours(
    picker.hourDropdown().props.value,
    picker.minuteDropdown().props.value,
    use24Hour ? undefined : picker.periodControl().props.value.toLowerCase()
  );

test('the Selected line and the time boxes of the date picker show the time Apply hands back', () => {
  const wrong = [];
  for (const { control, opened, use24Hour, click } of CLICKS) {
    const applied = [];
    const props = {
      opened: true,
      value: opened,
      minDate: FLOOR,
      title: 'End',
      onChange: (date) => applied.push(date),
      onClose: () => undefined
    };
    const picker = mountDateTimePicker(() => props, use24Hour);
    try {
      click(picker);
      picker.render();
      const line = lineTime(picker);
      const boxes = boxesTime(picker, use24Hour);
      picker.clickApply();
      assert.equal(applied.length, 1, `${control}: Apply handed back no date`);
      assert.ok(
        applied[0] >= FLOOR,
        `${control}: Apply handed back ${applied[0]}, before ${FLOOR}`
      );
      const stored = timeOf(applied[0]);
      if (line !== stored || boxes !== stored)
        wrong.push(
          `${control}, ${use24Hour ? 24 : 12}-hour clock: the line shows ${line}, the boxes ${boxes}, Apply hands back ${stored}`
        );
    } finally {
      picker.unmount();
    }
  }
  assert.deepEqual(wrong, [], 'the Selected line shows another time than Apply hands back');
});
