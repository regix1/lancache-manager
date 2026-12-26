import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { PREFILL_SERVICES, guestSession, mountPane } from './session-preferences-pane.mjs';

/**
 * Users > a guest session. The admin changes one setting, presses Save, and touches the same
 * setting again while the save is on the wire. The control ends where the admin left it, whether
 * the server stores or refuses the save, and Save is lit only over a change that is not stored.
 *
 * The shipped pane runs on a hook store over a server that holds one row; every write stays open
 * until the test stores or refuses it.
 */

const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';
const TOOLTIPS = 'activeSessions.preferencesModal.tooltips';

const steamAccess = (pane) =>
  elementsIn(pane.section(pane.view(), 'activeSessions.prefill.title')).find(
    (element) => element.type.name === 'ToggleSwitch'
  ).props;
const steamThreads = (pane) =>
  elementsIn(pane.view()).find(
    (element) => element.props.triggerAriaLabel === 'user.panes.prefs.threadsFor'
  ).props;

/** One setting per kind of draft: its control, its stored value and the value the admin picks. */
const SETTINGS = [
  {
    name: 'Sharp corners',
    control: (pane) => pane.rowSwitch(pane.view(), SHARP_CORNERS),
    old: 'off',
    changed: 'on'
  },
  { name: 'Steam threads', control: steamThreads, old: '4', changed: '16' },
  { name: 'Steam prefill', control: steamAccess, old: 'off', changed: 'on' }
];

/** Opens the pane, changes `setting` and presses Save, whose one write is then out. */
const saveSetting = async (setting) => {
  const pane = await mountPane(guestSession(), { steamMaxThreadCount: 4 });
  await pane.settle();
  assert.equal(setting.control(pane).value, setting.old);
  await pick(pane, setting, setting.changed);
  pane.saveButton(pane.view()).onSave();
  await pane.settle();
  assert.equal(pane.writes.length, 1);
  return pane;
};

const pick = async (pane, setting, value) => {
  setting.control(pane).onChange(value);
  await pane.settle();
  assert.equal(setting.control(pane).value, value);
};

/** Ends the one open write: stored as the server would show it, or refused. */
const end = async (pane, setting, answer) => {
  if (answer === 'refused') pane.writes[0].fail();
  else {
    pane.writes[0].release();
    // The permission push redraws the session with the access that was stored.
    if (setting.name === 'Steam prefill')
      pane.view(guestSession({ [PREFILL_SERVICES[0].sessionEnabledField]: true }));
  }
  await pane.settle();
};

for (const setting of SETTINGS) {
  for (const [answer, dirtyBack, dirtyAgain] of [
    ['stored', true, false],
    ['refused', false, true]
  ]) {
    test(`session pane: ${setting.name} put back while its save runs stays put back (${answer})`, async () => {
      const pane = await saveSetting(setting);
      await pick(pane, setting, setting.old);
      await end(pane, setting, answer);
      assert.equal(setting.control(pane).value, setting.old);
      assert.equal(pane.saveButton(pane.view()).dirty, dirtyBack);
      pane.unmount();
    });

    test(`session pane: ${setting.name} put back and picked again while its save runs keeps the pick (${answer})`, async () => {
      const pane = await saveSetting(setting);
      await pick(pane, setting, setting.old);
      await pick(pane, setting, setting.changed);
      await end(pane, setting, answer);
      assert.equal(setting.control(pane).value, setting.changed, 'the control moved by itself');
      assert.equal(pane.saveButton(pane.view()).dirty, dirtyAgain);
      pane.unmount();
    });
  }

  test(`session pane: ${setting.name} changed and put back while another setting saves is no change`, async () => {
    const pane = await mountPane(guestSession(), { steamMaxThreadCount: 4 });
    await pane.settle();
    pane.rowSwitch(pane.view(), TOOLTIPS).onChange('off');
    await pane.settle();
    pane.saveButton(pane.view()).onSave();
    await pane.settle();
    await pick(pane, setting, setting.changed);
    await pick(pane, setting, setting.old);
    await pane.releaseWrites();
    assert.equal(setting.control(pane).value, setting.old);
    assert.equal(pane.saveButton(pane.view()).dirty, false, 'Save stays lit with nothing to store');
    pane.unmount();
  });
}
