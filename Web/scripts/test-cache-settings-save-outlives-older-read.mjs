import assert from 'node:assert/strict';
import test from 'node:test';
import { SAVES, openCard } from './cache-settings-card.mjs';
import { quietConsole } from './component-hooks.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Storage > Cache settings. A read of a setting is still out (the socket came back and the page reads
 * again) when the admin saves a new value. The save answers first, and the older read answers after it with the value
 * the server held before the save. The page must keep showing the saved value: the change event that would read it
 * again never arrives while the socket is down. Every save on the card is checked, in every order of the older read's
 * send, the save's answer and the older read's answer.
 */

const STEPS = ['older read sent', 'save answered', 'older read answered'];
// A read is answered only after it was sent.
const ORDERS = ordersOf(STEPS).filter(
  (order) => order.indexOf('older read sent') < order.indexOf('older read answered')
);

test('a Cache settings save is not painted over by an older read that answers after it', async () => {
  assert.ok(SAVES.length > 0);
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
      for (const step of order) {
        if (step === 'older read sent') {
          await card.reconnect();
          // The reconnect reads the other setting too; it answers at once and is not part of this case.
          await card.answer(
            member.read === 'getCacheSliceSize' ? 'getCacheRemovalMode' : 'getCacheSliceSize'
          );
        } else if (step === 'save answered') await card.answer(member.save);
        else await card.answer(member.read);
      }
      // The change event the save sends never reaches this page.
      const shown = await quietConsole(async () => member.shown(card.page.drawOnce()));
      if (shown !== member.saved)
        wrong.push(
          `${member.name}, ${order.join(', then ')}: the server stores ${JSON.stringify(member.saved)} but the card shows ${JSON.stringify(shown)}`
        );
      card.page.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
