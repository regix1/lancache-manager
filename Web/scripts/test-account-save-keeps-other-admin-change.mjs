import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, readsSentBy } from './component-hooks.mjs';
import { ordersOf } from './transpile-module.mjs';
import { ACCOUNT_WRITES, account, openUsersPage, rowsOf } from './users-page.mjs';

/**
 * Another admin adds an account, so the server tells this Users page the accounts changed and the page reads the list
 * again. While that read is out, this admin saves a change of their own. The server stores the save, tells every page
 * the accounts changed (this one too) before it answers the save, and the page reads the list again once the change
 * notices stop for a second. Whatever order the reads and the save are answered in, the page must end on the list the
 * server holds: the other admin's account and this admin's own change.
 */

const READ_SENT = 'read with the other admin change sent';
const SAVE_SENT = 'save sent';
const RELOAD_SENT = 'reload after the save notice sent';
const READ_ANSWERED = 'read with the other admin change answered';
const SAVE_ANSWERED = 'save answered';
const RELOAD_ANSWERED = 'reload after the save notice answered';
// The server sends the save's notice after it stored the save, so the reload it starts follows the save; each
// request answers after it was sent.
const ORDERS = ordersOf([
  READ_SENT,
  SAVE_SENT,
  RELOAD_SENT,
  READ_ANSWERED,
  SAVE_ANSWERED,
  RELOAD_ANSWERED
]).filter(
  (order) =>
    order.indexOf(READ_SENT) < order.indexOf(SAVE_SENT) &&
    order.indexOf(SAVE_SENT) < order.indexOf(RELOAD_SENT) &&
    order.indexOf(READ_SENT) < order.indexOf(READ_ANSWERED) &&
    order.indexOf(SAVE_SENT) < order.indexOf(SAVE_ANSWERED) &&
    order.indexOf(RELOAD_SENT) < order.indexOf(RELOAD_ANSWERED)
);

const DAVE = account('account-dave', 'dave');

test('an account save does not drop another admin change read while it was out', async () => {
  assert.ok(ACCOUNT_WRITES.length > 0, 'no write was checked');
  assert.ok(ORDERS.length > 0, 'no order was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const write of ACCOUNT_WRITES) {
      for (const order of ORDERS) {
        const socket = eventHub();
        // The reload debounce: the test lets the second pass after the last notice when a step says so.
        let reloadDue = null;
        const screen = await openUsersPage(socket, (fire) => {
          reloadDue = fire;
        });
        const { page, server } = screen;
        const noticeThenReload = () => {
          socket.deliver('AccountsChanged');
          reloadDue();
        };
        const held = {};
        let saved;
        const pending = [];
        for (const step of order) {
          if (step === READ_SENT) {
            server.accounts = [...server.accounts, DAVE];
            held[READ_ANSWERED] = await readsSentBy(page, noticeThenReload);
          } else if (step === SAVE_SENT) {
            held[SAVE_ANSWERED] = await readsSentBy(page, () => {
              pending.push(write.save(page.drawOnce()));
              saved = write.store(server);
              socket.deliver('AccountsChanged');
            });
          } else if (step === RELOAD_SENT) {
            held[RELOAD_ANSWERED] = await readsSentBy(page, () => reloadDue());
          } else {
            assert.equal(held[step].length, 1, `${write.name}, ${order.join(', ')}: ${step}`);
            const [entry] = held[step];
            await page.answer([entry], step === SAVE_ANSWERED ? saved : entry.value);
          }
        }
        await Promise.all(pending);
        await page.settle();
        // A read the page sends after the steps (one it starts once the save answered) reaches the server too, and
        // is answered with the list the server holds by then.
        for (let pass = 0; pass < 5; pass += 1) {
          const later = page.reads.filter((entry) => entry.api.startsWith('GET '));
          if (later.length === 0) break;
          await page.answer(later, structuredClone(server.accounts));
        }
        const shown = screen.shown().sort();
        const kept = rowsOf(server.accounts).sort();
        if (JSON.stringify(shown) !== JSON.stringify(kept))
          wrong.push(
            `${write.name}, ${order.join(', then ')}: the server holds ${JSON.stringify(kept)} but the page shows ${JSON.stringify(shown)}`
          );
        page.unmount();
      }
    }
  } finally {
    globalThis.fetch = shippedFetch;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
