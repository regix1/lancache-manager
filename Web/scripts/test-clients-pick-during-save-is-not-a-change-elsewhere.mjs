import assert from 'node:assert/strict';
import test from 'node:test';
import { group, mountClients, rule, sorted } from './clients-page.mjs';

/**
 * Management > Clients: a mode picked while the pane's own Save is still out is newer than that
 * Save's answer, so it stays a draft. When the answer lands, the pane has not been changed by
 * another session: it shows no "changed elsewhere" line, and the next Save sends the newer pick.
 * Both panes that keep a mid-save draft are checked, in both orders of the second pick and the
 * answer.
 *
 * The shipped page and its panes are drawn on the shared renderer over a fake server whose PUT
 * answers only when the test releases it.
 */

const PANES = [
  {
    name: 'the Prefill traffic pane',
    open: (page) => page.choose('management.sections.clients.list.prefillTraffic'),
    stored: (mode) => rule('', mode, 'prefill', [])
  },
  {
    name: "a client's pane",
    open: async () => undefined,
    stored: (mode) => rule('10.0.0.1', mode)
  }
];

const ORDERS = [
  { pickFirst: true, label: 'the second pick comes before the answer' },
  { pickFirst: false, label: 'the answer comes before the second pick' }
];

test('a pick made while the pane saves is saved next, not reviewed as a change elsewhere', async () => {
  const wrong = [];
  for (const pane of PANES) {
    for (const order of ORDERS) {
      const page = mountClients({
        groups: [group(1, 'Den', ['10.0.0.1'])],
        knownIps: ['10.0.0.1']
      });
      await page.settle();
      await pane.open(page);
      await page.pickPaneMode('hide');
      page.server.holdPuts = true;
      await page.save();
      page.server.holdPuts = false;
      const answer = async () => {
        page.server.heldPuts.shift()();
        await page.settle();
      };
      if (order.pickFirst) {
        await page.pickPaneMode('exclude');
        await answer();
      } else {
        await answer();
        await page.pickPaneMode('exclude');
      }
      await page.save();

      const last = page.server.puts.at(-1);
      if (
        page.server.puts.length !== 2 ||
        JSON.stringify(sorted(last)) !== JSON.stringify(sorted([pane.stored('exclude')]))
      )
        wrong.push(
          `${pane.name}, when ${order.label}: ${page.server.puts.length} PUTs, the last ${JSON.stringify(last)}`
        );
    }
  }
  assert.deepEqual(wrong, [], wrong.join('; '));
});
