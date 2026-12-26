import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, ofType } from './component-tree.mjs';
import { mountDialog } from './schedule-dialog.mjs';

/**
 * The date range picker opens on and clears back to the current month in the display timezone,
 * rather than the browser's own month.
 */
test('DateRangePicker opens on and clears to the month of the display timezone', async (t) => {
  const zone = process.env.TZ;
  t.after(() => {
    if (zone === undefined) delete process.env.TZ;
    else process.env.TZ = zone;
  });

  const cases = [
    { browserZone: 'Pacific/Kiritimati', now: Date.UTC(2030, 0, 31, 20), month: 0 },
    { browserZone: 'Pacific/Pago_Pago', now: Date.UTC(2030, 1, 1, 5), month: 1 }
  ];

  const mountPicker = (startDate) =>
    mountDialog(
      'src/components/common/DateRangePicker.tsx',
      'DateRangePicker',
      {
        startDate,
        endDate: null,
        onStartDateChange: () => undefined,
        onEndDateChange: () => undefined,
        onClose: () => undefined
      },
      {
        useTranslation: () => ({ t: (key, options) => (options?.returnObjects ? [] : key) }),
        useEvents: () => ({ events: [] }),
        useReaderClock: () => ({ use24Hour: true, useLocalTimezone: false, useUtc: true }),
        useActiveExpiry: () => null
      }
    );

  for (const { browserZone, now, month } of cases) {
    process.env.TZ = browserZone;
    t.mock.timers.enable({ apis: ['Date'], now });
    const name = `${browserZone}, ${new Date(now).toISOString()}`;

    // Without a start date, the picker opens on the display zone's month.
    const opened = await mountPicker(null);
    try {
      const nav = () => ofType(opened.render(), 'CalendarNavigation')[0].props;
      assert.equal(
        nav().currentMonth.getMonth(),
        month,
        `${name}: the month the picker opens on without a start date`
      );
    } finally {
      opened.unmount();
    }

    // With a start date in another month, Clear returns to the display zone's month.
    const cleared = await mountPicker(new Date(Date.UTC(2030, 6, 10, 12)));
    try {
      const nav = () => ofType(cleared.render(), 'CalendarNavigation')[0].props;
      assert.equal(nav().currentMonth.getMonth(), 6, `${name}: opened on the start date's month`);
      const clearButton = elementsIn(cleared.render()).find(
        ({ type, props }) => type === 'button' && [props.children].flat().includes('common.clear')
      );
      assert.ok(clearButton, `${name}: Clear button exists`);
      clearButton.props.onClick();
      assert.equal(nav().currentMonth.getMonth(), month, `${name}: the month Clear returns to`);
    } finally {
      cleared.unmount();
      t.mock.timers.reset();
    }
  }
});
