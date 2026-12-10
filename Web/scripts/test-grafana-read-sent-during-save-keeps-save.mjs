import assert from 'node:assert/strict';
import test from 'node:test';
import { POLLING_PICKS, answerAll, openGrafanaCard } from './grafana-card.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Grafana. The admin picks a polling value and its save is still out when the card
 * reads its settings again (a reconnect read). The server answers that read before it applies the
 * save, so the read carries the old value. Whatever order the save's answer and the read's two GETs
 * reach the browser in, the dropdown must end on the value the save stored. Every dropdown on the
 * card that saves on a pick is checked.
 */

const ORDERS = ordersOf(['save answered', 'interval GET answered', 'game-limit GET answered']);

test('a read sent while a pick is saving never leaves the dropdown on the value from before the save', async () => {
  assert.ok(POLLING_PICKS.length > 0, 'no dropdown was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const pick of POLLING_PICKS) {
      for (const order of ORDERS) {
        const card = openGrafanaCard(pick);
        card.sendRead();
        await card.page.settle();
        await answerAll(card.page, card.reads, () => undefined, card.reply);
        const before = card.held();
        assert.equal(card.shown(), before, `${pick.name}: the card did not load`);

        // The pick's save leaves; then the connection comes back and the card reads again while
        // the server still holds the value from before the save.
        const saving = card.save();
        await card.page.settle();
        await card.reconnect();
        assert.ok(
          card.page.reads.some((entry) => entry.api === `POST ${pick.path}`),
          `${pick.name}: no save is out`
        );
        assert.ok(
          card.reads.every((api) => card.page.reads.some((entry) => entry.api === api)),
          `${pick.name}: the reconnect sent no read`
        );

        for (const step of order) {
          if (step === 'save answered')
            await answerAll(card.page, [`POST ${pick.path}`], card.store, card.reply);
          else if (step === 'interval GET answered')
            await answerAll(card.page, [card.reads[0]], () => undefined, card.reply);
          else await answerAll(card.page, [card.reads[1]], () => undefined, card.reply);
        }
        await saving;
        await card.page.settle();

        const shown = card.shown();
        const held = card.held();
        if (shown !== held)
          wrong.push(
            `${pick.name}, ${order.join(', then ')}: the server holds ${held} but the dropdown shows ${shown}`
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
