import assert from 'node:assert/strict';
import test from 'node:test';
import { turn as settle } from './component-hooks.mjs';
import { mountPane } from './guest-pane.mjs';
import { deferred } from './login-hook-drivers.mjs';

/**
 * The Guest access pane holds every change until its one Save button sends them. A change sends no
 * request; Save sends only the settings that changed, shows busy on itself alone, and a setting the
 * server refused keeps its change and names itself above Save.
 *
 * The whole shipped component runs here on a small hook store, and the test reads the props each
 * control and the Save button are drawn with, so it does not care how the component keeps state.
 */

/** Each request the pane sent, by the setting its URL names, answered when the test says. */
const holdRequests = () => {
  const requests = {};
  globalThis.fetch = (url, options) => {
    const key = String(url).split('/').pop();
    const answer = deferred();
    (requests[key] ??= []).push({ method: options?.method ?? 'GET', answer });
    return answer.promise;
  };
  return requests;
};

const ok = { ok: true, status: 200, json: async () => ({}) };

test('guest access: a change sends nothing until Save is clicked', async () => {
  const requests = holdRequests();
  try {
    const pane = mountPane();
    assert.equal(pane.draw().save.dirty, false, 'Save is enabled with nothing changed');

    pane.draw().toggles.sharpCorners.onChange('on');
    await settle();
    const changed = pane.draw();
    assert.deepEqual(requests, {}, 'the change was saved before Save was clicked');
    assert.equal(changed.toggles.sharpCorners.value, 'on', 'the change does not show');
    assert.equal(changed.save.dirty, true);

    changed.save.onSave();
    await settle();
    const saving = pane.draw();
    assert.equal(requests.sharpCorners?.length, 1);
    assert.equal(requests.sharpCorners[0].method, 'PATCH');
    assert.equal(saving.save.saving, true, 'Save does not show busy while it runs');
    for (const toggle of Object.values(saving.toggles))
      assert.notEqual(toggle.loading, true, 'a control shows busy while Save runs');

    requests.sharpCorners[0].answer.resolve(ok);
    await settle();
    const saved = pane.draw();
    assert.equal(saved.save.saving, false);
    assert.equal(saved.save.dirty, false, 'the saved change still counts as unsaved');
    assert.equal(saved.toggles.sharpCorners.value, 'on');
  } finally {
    delete globalThis.fetch;
  }
});

test('guest access: Save sends only the settings that changed, and a repeat click is ignored', async () => {
  const requests = holdRequests();
  try {
    const pane = mountPane();
    pane.draw().toggles.disableTooltips.onChange('off');
    pane.draw().toggles.signIn.onChange('off');
    // Changed and set back: no change left to send.
    pane.draw().toggles.showDatasourceLabels.onChange('off');
    pane.draw().toggles.showDatasourceLabels.onChange('on');

    pane.draw().save.onSave();
    pane.draw().save.onSave();
    await settle();
    assert.deepEqual(Object.keys(requests), ['disableTooltips']);
    assert.equal(requests.disableTooltips.length, 1, 'the repeat click sent the change again');
    assert.deepEqual(pane.lockCalls, [true], 'the sign-in lock was not stored once');
    requests.disableTooltips[0].answer.resolve(ok);
    await settle();
    assert.equal(pane.draw().save.dirty, false);
  } finally {
    delete globalThis.fetch;
  }
});

test('guest access: a refused setting keeps its change and names itself above Save', async () => {
  const requests = holdRequests();
  try {
    const pane = mountPane();
    pane.draw().toggles.sharpCorners.onChange('on');
    pane.draw().save.onSave();
    await settle();
    requests.sharpCorners[0].answer.resolve({ ok: false, status: 500 });
    await settle();

    const failed = pane.draw();
    assert.equal(failed.toggles.sharpCorners.value, 'on', 'the refused change was dropped');
    assert.equal(failed.save.dirty, true, 'Save cannot send the refused change again');
    assert.equal(failed.save.saving, false);
    assert.equal(failed.failure?.title, 'user.guest.errors.updateDefault');

    // The failure stays while the next Save runs, and a stored retry clears it.
    failed.save.onSave();
    await settle();
    assert.ok(pane.draw().failure, 'the failure was cleared at the click');
    requests.sharpCorners[1].answer.resolve(ok);
    await settle();
    assert.equal(pane.draw().failure, null);
  } finally {
    delete globalThis.fetch;
  }
});
