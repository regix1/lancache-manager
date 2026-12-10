import assert from 'node:assert/strict';
import test from 'node:test';
import { POLLING_PICKS, answerAll, dropdown, openGrafanaCard } from './grafana-card.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Grafana. The card shows the setting the server holds. The admin picks a new value in
 * one of its dropdowns, then a second value before the first save answers, and the server refuses
 * both saves, so it keeps the value it held. The dropdown must show that value again, in either
 * order of the two refusals. Every dropdown on the card that saves on a pick is checked.
 */

const PICK_VALUES = {
  interval: { first: '30', second: '60' },
  gameLimit: { first: '200', second: '50' }
};
const PICKS = POLLING_PICKS.map((pick) => ({ ...pick, ...PICK_VALUES[pick.setting] }));
const ORDERS = ordersOf(['first pick refused', 'second pick refused']);

test('a dropdown whose two quick picks are both refused shows the value the server kept', async () => {
  assert.ok(PICKS.length > 0, 'no dropdown was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const pick of PICKS) {
      for (const order of ORDERS) {
        const card = openGrafanaCard({ ...pick, picked: pick.first });
        card.sendRead();
        await card.page.settle();
        await answerAll(card.page, card.reads, () => undefined, card.reply);
        assert.equal(card.shown(), card.held(), `${pick.name}: the card did not load`);

        const saves = [];
        for (const value of [pick.first, pick.second]) {
          saves.push(dropdown(card.page.drawOnce(), pick.placeholder).onChange(value));
          await card.page.settle();
        }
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
        await Promise.all(saves);
        await card.page.settle();

        const shown = card.shown();
        if (shown !== card.held())
          wrong.push(
            `${pick.name}, ${order.join(', then ')}: the server holds ${card.held()} but the dropdown shows ${shown}`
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
