import assert from 'node:assert/strict';
import test from 'node:test';
import { mountPanel } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On the Prefill page an admin picks a connection count, then picks again before the first save
 * answers. The last pick is what the admin asked for: once it is made, the picker must show it after
 * every server answer, and the server must end up storing it, whatever order the server answers the
 * saves in. Each stored save makes the server broadcast PrefillDefaultsChanged, and the page reads its
 * defaults again. The shipped prefill page is drawn on a hook store; the test reads the connection
 * count the picker is handed and picks through the picker's own change prop, with every save held
 * until the test answers it.
 */

const mountPage = async () => {
  const page = await mountPanel({ supportedOperatingSystems: ['windows'] });
  return {
    ...page,
    shows: () => page.propsOf('PrefillCommandButtons').maxConcurrency,
    pick: async (value) => {
      page.propsOf('PrefillCommandButtons').onMaxConcurrencyChange(value);
      await page.settle();
    }
  };
};

const PICKS = [
  ['4', '8'],
  ['8', '16', '8']
];

test('the last connection count picked wins on screen and on the server, whichever save answers first', async () => {
  const wrong = [];
  for (const picks of PICKS) {
    for (const order of ordersOf(picks.map((_, at) => at))) {
      const page = await mountPage();
      for (const value of picks) await page.pick(value);
      const last = picks[picks.length - 1];
      const label = `picks ${picks.join(', ')}, saves answered in the order ${order.map((at) => `${picks[at]} (pick ${at + 1})`).join(', ')}`;
      const shown = [page.shows()];
      // Answer the saves the page has sent in this order; a save sent later goes after them.
      for (let step = 0; step < 10 && page.server.pending.length > 0; step += 1) {
        const rank = (save) => {
          const at = order.indexOf(save.index);
          return at === -1 ? order.length + save.index : at;
        };
        const next = [...page.server.pending].sort((a, b) => rank(a) - rank(b))[0];
        await page.answer(next);
        shown.push(page.shows());
      }
      if (shown.some((value) => value !== last))
        wrong.push(
          `${label}: after the last pick (${last}) the picker showed ${shown.join(' -> ')} as the saves answered`
        );
      const stored = page.server.stored.maxConcurrency;
      if (stored !== last)
        wrong.push(`${label}: the server stores ${stored}, not the last pick ${last}`);
    }
  }
  assert.deepEqual(wrong, [], `an older connection-count pick won: ${wrong.join('; ')}`);
});
