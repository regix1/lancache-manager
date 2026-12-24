import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import { hookStore, saveFailure, turns } from './component-hooks.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { mountPane, SAVE_FAILED_KEY } from './session-preferences-pane.mjs';
import { normalizePath, repository, sourceFiles } from './source-contracts.mjs';

/**
 * A pane that saves with a Save bar shows a failed save in its own box. The save can answer after
 * the person picked another row, when the pane and its box are gone; the failure is then told as a
 * notification, and only then.
 */

const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';

test('a failure is drawn by a pane on screen and notified for a pane that left', () => {
  const notices = [];
  const { hooks, draw, unmount } = hookStore();
  const useSaveFailure = saveFailure(hooks, (...told) => notices.push(told));
  const view = () =>
    draw(() => useSaveFailure(({ text }) => ({ title: 'Not saved', reason: text })));

  view()[1](failedAttempt('refused'));
  assert.equal(view()[0].text, 'refused', 'the pane draws its failure');
  assert.deepEqual(notices, [], 'a pane on screen raises no notification');

  const setAfterLeaving = view()[1];
  unmount();
  setAfterLeaving(null);
  assert.deepEqual(notices, [], 'a save that ended well says nothing');
  setAfterLeaving(failedAttempt('refused again'));
  assert.deepEqual(notices, [['Not saved', 'refused again']]);
});

test('a session save refused after another row was picked is told once', async () => {
  for (const leaves of [false, true]) {
    const pane = await mountPane(
      { id: `session-${leaves}`, sessionType: 'user', isCurrentSession: false },
      {}
    );
    await pane.settle();
    pane.rowSwitch(pane.view(), SHARP_CORNERS).onChange('on');
    pane.saveButton(pane.view()).onSave();
    await pane.settle();
    assert.equal(pane.writes.length, 1, 'Save sent no write');

    if (leaves) pane.unmount();
    pane.writes[0].fail();
    await turns(10);

    if (leaves) {
      assert.deepEqual(pane.notices, [{ title: SAVE_FAILED_KEY, reason: 'refused' }]);
    } else {
      assert.equal(pane.saveButton(pane.view()).failure.props.title, SAVE_FAILED_KEY);
      assert.deepEqual(pane.notices, [], 'the pane shows the failure itself');
    }
  }
});

test('every pane with a Save bar keeps its failure in useSaveFailure', () => {
  const panes = sourceFiles().filter(
    ({ file, text }) => /<SaveBar\b/.test(text) && !file.endsWith('SaveBar.tsx')
  );
  assert.ok(panes.length > 0, 'no component draws a SaveBar, so the rule checked nothing');
  assert.deepEqual(
    panes
      .filter(({ text }) => !/\buseSaveFailure</.test(text))
      .map(({ file }) => normalizePath(path.relative(repository, file))),
    [],
    'these lose a failure that arrives after the pane left'
  );
});
