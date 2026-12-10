import assert from 'node:assert/strict';
import test from 'node:test';
import { POLLING_PICKS, answerAll, openGrafanaCard } from './grafana-card.mjs';
import { ordersOf } from './transpile-module.mjs';
import { ACCOUNT_WRITES, openUsersPage } from './users-page.mjs';

/**
 * A read of a screen's list or settings is still out when the admin saves a change on that screen.
 * The server answered that read from before the save, so when it lands after the save went out it
 * carries the old value, and the screen must keep showing what the save stored. No change event
 * repairs it here: the live connection is down (Users page), or no event is sent for the setting at
 * all (Management > Grafana). Every write on both screens is checked, in every order of the save's
 * answer and the older read's answer.
 */

const STEPS = ['older read sent', 'save sent', 'save answered', 'older read answered'];
// The read is still out when the save is made, and each request answers after it was sent.
const ORDERS = ordersOf(STEPS).filter(
  (order) =>
    order.indexOf('older read sent') < order.indexOf('save sent') &&
    order.indexOf('save sent') < order.indexOf('save answered') &&
    order.indexOf('save sent') < order.indexOf('older read answered')
);

const USERS_WRITES = ACCOUNT_WRITES.map((write) => ({
  name: write.name,
  api: write.api,
  open: async () => {
    const screen = await openUsersPage();
    return {
      ...screen,
      save: () => write.save(screen.page.drawOnce()),
      store: () => write.store(screen.server)
    };
  }
}));

const GRAFANA_WRITES = POLLING_PICKS.map((write) => ({
  name: write.name,
  api: `POST ${write.path}`,
  open: async () => openGrafanaCard(write)
}));

const WRITES = [...USERS_WRITES, ...GRAFANA_WRITES];

test('a save is not painted over by a read that was already out when it was made', async () => {
  assert.ok(WRITES.length > 0, 'no write was checked');
  const shippedFetch = globalThis.fetch;
  const wrong = [];
  try {
    for (const write of WRITES) {
      for (const order of ORDERS) {
        const screen = await write.open();
        const pending = [];
        for (const step of order) {
          if (step === 'older read sent') pending.push(screen.sendRead());
          else if (step === 'save sent') {
            assert.ok(
              screen.page.reads.some((entry) => screen.reads.includes(entry.api)),
              `${write.name}: no read is out before the save`
            );
            pending.push(screen.save());
          } else if (step === 'save answered')
            await answerAll(screen.page, [write.api], screen.store, screen.reply);
          else await answerAll(screen.page, screen.reads, () => undefined, screen.reply);
          await screen.page.settle();
        }
        await Promise.all(pending);
        await screen.page.settle();
        const shown = screen.shown();
        const held = screen.held();
        if (JSON.stringify(shown) !== JSON.stringify(held))
          wrong.push(
            `${write.name}, ${order.slice(2).join(', then ')}: the server holds ${JSON.stringify(held)} but the screen shows ${JSON.stringify(shown)}`
          );
        screen.page.unmount();
      }
    }
  } finally {
    globalThis.fetch = shippedFetch;
    delete globalThis.window;
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
