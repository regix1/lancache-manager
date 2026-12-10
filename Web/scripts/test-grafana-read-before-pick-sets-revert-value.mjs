import assert from 'node:assert/strict';
import test from 'node:test';
import { POLLING_PICKS, answerAll, dropdown, openGrafanaCard } from './grafana-card.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Grafana. The card tracks the last value the server confirmed for each polling
 * dropdown across both reads and saves. A read sent between two picks that are both refused sets
 * the value the dropdown reverts to; a read sent before a pick that saves does not overwrite what
 * that save confirmed when the read answers last. Every dropdown on the card that saves on a pick
 * is checked.
 */

const PICK_VALUES = {
  interval: { first: '30', second: '60', other: '5' },
  gameLimit: { first: '200', second: '50', other: '20' }
};
const PICKS = POLLING_PICKS.map((pick) => ({ ...pick, ...PICK_VALUES[pick.setting] }));

const REFUSAL_ORDERS = ordersOf(['first pick refused', 'second pick refused']);

test('a read sent between two refused picks sets the value the dropdown reverts to', async () => {
  assert.ok(PICKS.length > 0, 'no dropdown was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const pick of PICKS) {
      for (const order of REFUSAL_ORDERS) {
        const card = openGrafanaCard(pick);
        card.sendRead();
        await card.page.settle();
        await answerAll(card.page, card.reads, () => undefined, card.reply);
        assert.equal(card.shown(), card.held(), `${pick.name}: the card did not load`);

        const firstSave = dropdown(card.page.drawOnce(), pick.placeholder).onChange(pick.first);
        await card.page.settle();

        // Another admin saves a third value before the reconnect read is sent.
        card.server[pick.setting] = Number(pick.other);
        await card.reconnect();

        const secondSave = dropdown(card.page.drawOnce(), pick.placeholder).onChange(pick.second);
        await card.page.settle();

        // The reconnect read answers with the other admin's value while both picks are still out.
        await answerAll(card.page, card.reads, () => undefined, card.reply);

        for (const step of order) {
          const value = step === 'first pick refused' ? pick.first : pick.second;
          const index = card.page.reads.findIndex(
            (entry) =>
              entry.api === `POST ${pick.path}` &&
              JSON.parse(entry.args[0].body)[pick.setting] === Number(value)
          );
          assert.notEqual(index, -1, `${pick.name}: no save of ${value} is out`);
          card.page.reads.splice(index, 1)[0].resolve({ ok: false, status: 500 });
          await card.page.settle();
        }
        await Promise.all([firstSave, secondSave]);
        await card.page.settle();

        const shown = card.shown();
        if (shown !== pick.other)
          wrong.push(
            `${pick.name}, ${order.join(', then ')}: the server holds ${pick.other} but the dropdown shows ${shown}`
          );
        card.page.unmount();
      }
    }
  } finally {
    globalThis.fetch = shippedFetch;
    delete globalThis.window;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a read sent before a pick that saved does not paint the older value back when it answers last', async () => {
  assert.ok(PICKS.length > 0, 'no dropdown was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const pick of PICKS) {
      const card = openGrafanaCard(pick);
      card.sendRead();
      await card.page.settle();
      await answerAll(card.page, card.reads, () => undefined, card.reply);
      const initial = card.held();
      assert.equal(card.shown(), initial, `${pick.name}: the card did not load`);

      // A second read leaves while the server still holds the initial value.
      await card.reconnect();

      const saving = dropdown(card.page.drawOnce(), pick.placeholder).onChange(pick.first);
      await card.page.settle();

      const index = card.page.reads.findIndex(
        (entry) =>
          entry.api === `POST ${pick.path}` &&
          JSON.parse(entry.args[0].body)[pick.setting] === Number(pick.first)
      );
      assert.notEqual(index, -1, `${pick.name}: no save of ${pick.first} is out`);
      card.server[pick.setting] = Number(pick.first);
      card.page.reads.splice(index, 1)[0].resolve(card.reply({}));
      await saving;
      await card.page.settle();

      // The older read now answers with the value from before the save.
      await answerAll(card.page, card.reads, () => undefined, card.reply);

      const shown = card.shown();
      if (shown !== pick.first)
        wrong.push(
          `${pick.name}: the server holds ${pick.first} after the save, but the older read (${initial}) left the dropdown on ${shown}`
        );
      card.page.unmount();
    }
  } finally {
    globalThis.fetch = shippedFetch;
    delete globalThis.window;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
