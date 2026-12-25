import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { harness, mountKeyModal } from './steam-api-key-modal.mjs';

test('a Steam Web API key typed during a save stays, and the next Save stores it', async () => {
  for (const step of [false, true]) {
    for (const [typed, ends] of [
      ['NEWER', 0],
      [null, 1],
      ['KEY ', 1]
    ]) {
      const label = `${step ? 'wizard step' : 'dialog'}, typed ${typed}`;
      const form = mountKeyModal({ step });
      try {
        const { pending } = await form.startSave();
        if (typed !== null) form.type(typed);
        harness.saves[0].resolve();
        await pending;
        await turns(2);
        assert.equal(form.closed(), ends, `${label}: times ended after the first save`);
        if (ends === 1) continue;

        assert.equal(form.input().props.value, typed, `${label}: the typed key is gone`);
        const next = await form.save();
        harness.saves[1].resolve();
        await next.pending;
        await turns(2);
        assert.deepEqual(
          harness.saves.map(({ key }) => key),
          ['KEY', typed],
          label
        );
        assert.equal(form.closed(), 1, `${label}: times ended after the second save`);
      } finally {
        form.unmount();
      }
    }
  }
});

test('closing or unmounting the Steam Web API key dialog during a save still settles it as saved and refreshes status', async () => {
  const failures = [];
  for (const mode of ['close', 'unmount']) {
    const modal = mountKeyModal();
    const { pending } = await modal.startSave();
    const wait = deferred();
    pending.then(
      () => wait.resolve(),
      () => wait.resolve()
    );

    if (mode === 'close') {
      modal.closeModal();
      modal.render();
    } else {
      modal.unmount();
    }

    harness.saves[0].resolve();
    await wait.promise;
    await turns(4);

    const [card] = modal.cards();
    if (!card || card.message !== 'signalr.steamWebApi.keySaved' || card.details?.canceled) {
      failures.push(
        `${mode}: expected card signalr.steamWebApi.keySaved (canceled=false), got ${JSON.stringify(card)}`
      );
    }
    if (modal.refreshes() !== 1) {
      failures.push(
        `${mode}: expected 1 status refresh after save landed, got ${modal.refreshes()}`
      );
    }
    const expectedCloses = mode === 'close' ? 1 : 0;
    if (modal.closed() !== expectedCloses) {
      failures.push(`${mode}: expected ${expectedCloses} onClose call(s), got ${modal.closed()}`);
    }
    if (mode === 'close') modal.unmount();
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});
