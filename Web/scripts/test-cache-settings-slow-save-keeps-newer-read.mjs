import assert from 'node:assert/strict';
import test from 'node:test';
import { SAVES, openCard } from './cache-settings-card.mjs';
import { quietConsole } from './component-hooks.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Storage > Cache settings. The admin saves a setting; the server stores it at once but its answer is
 * slow. The socket drops, so this page hears no change event, and another admin saves a different value. The socket
 * comes back and the page reads the setting again, so that read carries the other admin's value. The page must end
 * on what the server holds, the other admin's value, in every order of the other admin's save, the read's send, the
 * read's answer and the slow save's answer. Every save on the card is checked.
 */

const STEPS = ['other admin saved', 'read sent', 'read answered', 'save answered'];
// Only a read sent after the other admin's save can carry it, and a read is answered only after it was sent.
const ORDERS = ordersOf(STEPS).filter(
  (order) =>
    order.indexOf('other admin saved') < order.indexOf('read sent') &&
    order.indexOf('read sent') < order.indexOf('read answered')
);

test("a slow Cache settings save does not paint over a newer read that carries another admin's save", async () => {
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
      // The save reached the server and was stored; only its answer is still on the way.
      card.server[member.read] = member.saved;
      for (const step of order) {
        if (step === 'other admin saved') card.server[member.read] = member.before;
        else if (step === 'read sent') {
          await card.reconnect();
          // The reconnect reads the other setting too; it answers at once and is not part of this case.
          await card.answer(
            member.read === 'getCacheSliceSize' ? 'getCacheRemovalMode' : 'getCacheSliceSize'
          );
        } else if (step === 'read answered') await card.answer(member.read);
        else {
          // The save was stored when it arrived, so its late answer changes nothing on the server.
          const index = card.page.reads.findIndex((entry) => entry.api === member.save);
          card.page.reads.splice(index, 1)[0].resolve();
          await card.page.settle();
        }
      }
      // A read the page sends from here on gets what the server holds now.
      const shown = await quietConsole(async () => {
        while (card.page.reads.some((entry) => entry.api === member.read))
          await card.answer(member.read);
        return member.shown(card.page.drawOnce());
      });
      if (shown !== member.before)
        wrong.push(
          `${member.name}, ${order.join(', then ')}: the server holds ${JSON.stringify(member.before)} but the card shows ${JSON.stringify(shown)}`
        );
      card.page.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
