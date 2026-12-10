import test from 'node:test';
import assert from 'node:assert/strict';
import { SAVES, openCard } from './cache-settings-card.mjs';
import { quietConsole } from './component-hooks.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Storage > Cache settings, with two admins. This admin saves a setting; the server stores it, but the
 * answer is slow. Meanwhile another admin saves the setting back to its earlier value, the server broadcasts the change,
 * and this card reads the setting again. The server now holds the other admin's value, so the card must show it, and a
 * save answer that lands after that read must not paint the older, overwritten value over it.
 *
 * Every save on the card is checked, in every order of the change read's send, its answer and this save's answer,
 * except the order where this save answers between the read's send and its answer: there the card cannot tell the read
 * from one sent before the save was stored, which `test-cache-settings-save-outlives-older-read.mjs` covers.
 */

const READ_SENT = 'other admin saves, change read sent';
const READ_ANSWERED = 'change read answered';
const SAVE_ANSWERED = 'this save answered';
const ORDERS = ordersOf([READ_SENT, READ_ANSWERED, SAVE_ANSWERED]).filter((order) => {
  const sent = order.indexOf(READ_SENT);
  const answered = order.indexOf(READ_ANSWERED);
  const saved = order.indexOf(SAVE_ANSWERED);
  // A read is answered only after it was sent, and the save does not answer while the read is out with no answer.
  return sent < answered && !(sent < saved && saved < answered);
});

/** The change event a save of each setting broadcasts (`CacheSettings.tsx` listens for these). */
const CHANGE_EVENTS = {
  getCacheRemovalMode: 'CacheRemovalModeChanged',
  getCacheSliceSize: 'CacheSliceSizeChanged'
};

test('a Cache settings save answer does not paint over a newer value another admin saved', async () => {
  assert.ok(SAVES.length > 0);
  assert.ok(ORDERS.length > 0);
  const wrong = [];
  for (const member of SAVES) {
    for (const order of ORDERS) {
      const card = openCard();
      card.server[member.read] = member.before;
      card.page.drawOnce();
      await card.page.settle();
      await card.answer('getCacheRemovalMode');
      await card.answer('getCacheSliceSize');
      assert.equal(member.shown(card.page.drawOnce()), member.before, `${member.name}: loaded`);

      await member.click(card.page);
      await card.page.settle();
      // The server stores this save; its answer is still on the way.
      card.server[member.read] = member.saved;
      // The other admin saves the setting back to its earlier value.
      const newest = member.before;
      for (const step of order) {
        if (step === READ_SENT) {
          card.server[member.read] = newest;
          card.hub.deliver(CHANGE_EVENTS[member.read]);
          await card.page.settle();
        } else if (step === READ_ANSWERED) await card.answer(member.read);
        else await card.answer(member.save);
      }
      const shown = await quietConsole(async () => member.shown(card.page.drawOnce()));
      if (shown !== newest)
        wrong.push(
          `${member.name}, ${order.join(', then ')}: the server holds the other admin's ${JSON.stringify(newest)} but the card shows ${JSON.stringify(shown)}`
        );
      card.page.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
