import assert from 'node:assert/strict';
import test from 'node:test';
import { answerAll } from './grafana-card.mjs';
import { ordersOf } from './transpile-module.mjs';
import { ACCOUNT_WRITES, openUsersPage } from './users-page.mjs';

/**
 * The Users page remembers the account a person last opened and keeps it open on the next visit. It
 * judges that pick against the accounts list only once the list has loaded and no first load is
 * under way (`UserTab.tsx`, `accountsReady`); a pick whose account is not in a loaded list is
 * dropped from storage and the pane switches to the person's own session. While the first list
 * read is still out, the person creates an account. Whatever order the save and the first read
 * answer in, the list must never report itself loaded without the accounts the server holds, or the
 * remembered pick is thrown away although its account exists.
 */

const CREATE = ACCOUNT_WRITES.find((write) => write.api === 'POST /api/accounts');
const STEPS = ['save sent', 'save answered', 'first read answered'];
// The first read is out from the page's mount, and the save answers after it was sent.
const ORDERS = ordersOf(STEPS).filter(
  (order) => order.indexOf('save sent') < order.indexOf('save answered')
);

/** What the page does with the remembered pick of `picked` on this draw of the accounts hook. */
const pickDropped = (hook, picked) =>
  hook.loaded && !hook.loading && !hook.accounts.some((row) => row.id === picked.id);

test('an account saved during the first list read does not lose the remembered account pick', async () => {
  assert.ok(CREATE, 'the Users page has no account create');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const order of ORDERS) {
      const screen = await openUsersPage(undefined, undefined, false);
      const picked = screen.server.accounts[0];
      const seen = [];
      const look = (after) => {
        const hook = screen.page.drawOnce();
        if (pickDropped(hook, picked))
          seen.push(
            `after ${after} the list reads as loaded with ${JSON.stringify(screen.shown())}, so the remembered pick of ${picked.username} is dropped although the server holds ${JSON.stringify(screen.held())}`
          );
      };
      const pending = [];
      look('the page opened');
      for (const step of order) {
        if (step === 'save sent') pending.push(CREATE.save(screen.page.drawOnce()));
        else if (step === 'save answered')
          await answerAll(
            screen.page,
            [CREATE.api],
            () => CREATE.store(screen.server),
            screen.reply
          );
        else await answerAll(screen.page, screen.reads, () => undefined, screen.reply);
        await screen.page.settle();
        look(step);
      }
      await Promise.all(pending);
      // Any read the page sent again answers with what the server holds now.
      while (screen.page.reads.some((entry) => screen.reads.includes(entry.api))) {
        await answerAll(screen.page, screen.reads, () => undefined, screen.reply);
        look('the next list read answered');
      }
      if (JSON.stringify(screen.shown()) !== JSON.stringify(screen.held()))
        seen.push(
          `at the end the screen shows ${JSON.stringify(screen.shown())} but the server holds ${JSON.stringify(screen.held())}`
        );
      if (seen.length > 0) wrong.push(`${order.join(', then ')}: ${seen[0]}`);
      screen.page.unmount();
    }
  } finally {
    globalThis.fetch = shippedFetch;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
