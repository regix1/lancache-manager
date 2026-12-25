import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, featureTree, ofType } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { make, moduleUrl } from './transpile-module.mjs';

const DIALOG =
  'src/components/features/management/schedules/custom-schedule/CustomScheduleModal.tsx';
const BASE_KEY = 'management.schedules.customSchedule';
const t = (key) => key;

// Expressions the repeat controls cannot show; each has a run inside every window below.
const EXPRESSIONS = ['0 3 1,15 * *', '0 3 * * 1-5', '*/30 * * * *'];
const NO_WINDOW = { windowStart: null, windowEnd: null };
const NIGHT = { windowStart: '01:00', windowEnd: '05:00' };

const timeFields = (tree, label) =>
  elementsIn(tree).find((element) => element.props.time && element.props.label === label);
const WINDOW_CHANGES = {
  'window switched on': {
    from: NO_WINDOW,
    to: { windowStart: '22:00', windowEnd: '06:00' },
    change: (tree) => ofType(tree, 'ToggleSwitch')[0].props.onChange('true')
  },
  'window switched off': {
    from: NIGHT,
    to: NO_WINDOW,
    change: (tree) => ofType(tree, 'ToggleSwitch')[0].props.onChange('false')
  },
  'window start changed': {
    from: NIGHT,
    to: { ...NIGHT, windowStart: '02:00' },
    change: (tree) =>
      timeFields(tree, `${BASE_KEY}.window.from`).props.onChange({ hour: 2, minute: 0 })
  },
  'window end changed': {
    from: NIGHT,
    to: { ...NIGHT, windowEnd: '04:00' },
    change: (tree) =>
      timeFields(tree, `${BASE_KEY}.window.to`).props.onChange({ hour: 4, minute: 0 })
  }
};

const mountDialog = async () => {
  const { hooks, draw, unmount } = hookStore();
  const { Root: Dialog, draw: drawFeatures } = await featureTree(
    DIALOG,
    'CustomScheduleModal',
    {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      // The time zone menu is not read here, and its few hundred rows take most of each draw.
      listZoneRegions: () => [],
      useReaderClock: () => ({ use24Hour: true, useLocalTimezone: false, useUtc: true }),
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', { ...hooks, ApiError })
    },
    { '@/i18n': moduleUrl("export default { t: (key) => key, language: 'en' };") }
  );
  const sent = [];
  const props = {
    opened: false,
    intervalHours: 24,
    schedule: null,
    onClose: () => undefined,
    onApply: async (applied) => {
      sent.push(applied);
      return { status: 'saved' };
    }
  };
  const render = () => draw(() => drawFeatures(Dialog(props)));
  const boxes = () => elementsIn(render()).filter((element) => element.type === 'input');
  return {
    sent,
    props,
    unmount,
    render,
    /** Closes the dialog and opens it on `schedule`, which fills the form in an effect. */
    open: (schedule) => {
      sent.length = 0;
      props.opened = false;
      render();
      Object.assign(props, { opened: true, schedule });
      render();
    },
    expression: () =>
      boxes()
        .map((box) => box.props.value)
        .join(' '),
    type: (expression) => {
      for (const [index, value] of expression.split(' ').entries())
        boxes()[index].props.onChange({ target: { value } });
    },
    save: async () => {
      const button = buttonLabeled(render(), `${BASE_KEY}.save`);
      if (!button.props.disabled) button.props.onClick();
      await turns(4);
    }
  };
};

test('a change of the time window keeps a hand-written cron expression', async (t) => {
  const wrong = [];
  const dialog = await mountDialog();
  t.after(dialog.unmount);
  for (const expression of EXPRESSIONS) {
    for (const [name, { from, to, change }] of Object.entries(WINDOW_CHANGES)) {
      for (const typed of [false, true]) {
        dialog.open({ expression: typed ? '0 3 * * *' : expression, timeZoneId: 'UTC', ...from });
        if (typed) dialog.type(expression);
        assert.equal(dialog.expression(), expression, 'the boxes do not show the expression');
        change(dialog.render());
        const shown = dialog.expression();
        await dialog.save();
        const [applied] = dialog.sent;
        const kept =
          shown === expression &&
          applied?.expression === expression &&
          applied.windowStart === to.windowStart &&
          applied.windowEnd === to.windowEnd;
        if (!kept)
          wrong.push(
            `${expression} ${typed ? 'typed' : 'saved before'}, ${name}: the boxes show ${shown}, ${applied ? `Save sends ${applied.expression} from ${applied.windowStart} to ${applied.windowEnd}` : 'Save sends nothing'}`
          );
      }
    }
  }
  assert.deepEqual(wrong, [], 'the window change replaced the expression');
});

test('an expression typed while the schedule is being saved stays, and the next Save stores it', async (t) => {
  const opened = { expression: '0 3 * * *', timeZoneId: 'UTC', ...NO_WINDOW };
  const dialog = await mountDialog();
  t.after(dialog.unmount);
  for (const typing of [true, false]) {
    // The server stores at once and answers when the test says so.
    let stored = opened;
    const answers = [];
    const closed = [];
    dialog.open(opened);
    dialog.props.onClose = () => closed.push(true);
    dialog.props.onApply = (applied, expected) => {
      const answer = deferred();
      const accepted =
        expected.intervalHours === 24 && expected.customSchedule.expression === stored.expression;
      if (accepted) stored = applied;
      answers.push(() =>
        answer.resolve(
          accepted
            ? { status: 'saved' }
            : { status: 'stale', current: { intervalHours: 24, customSchedule: stored } }
        )
      );
      return answer.promise;
    };

    dialog.type('0 4 * * *');
    await dialog.save();
    if (typing) dialog.type('0 5 * * *');
    answers[0]();
    await turns(4);
    dialog.render();
    if (!typing) {
      assert.deepEqual(closed, [true], 'the dialog did not close without newer text');
      continue;
    }

    assert.deepEqual(closed, [], 'the dialog closed over the newer expression');
    assert.equal(dialog.expression(), '0 5 * * *');
    const save = buttonLabeled(dialog.render(), `${BASE_KEY}.save`).props;
    assert.equal(save.disabled, false, 'Save is off beside newer text');

    // The saved version is what counts as unchanged now.
    dialog.type('0 4 * * *');
    assert.equal(buttonLabeled(dialog.render(), `${BASE_KEY}.save`).props.disabled, true);
    dialog.type('0 5 * * *');
    await dialog.save();
    answers[1]();
    await turns(4);
    assert.deepEqual(closed, [true], 'the second save did not close the dialog');
    assert.equal(stored.expression, '0 5 * * *');
  }
});
