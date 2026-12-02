import assert from 'node:assert/strict';
import test from 'node:test';
import { mountPanel } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On the Prefill page an admin changes the platform list, then changes it again before the first
 * save answers. The last pick is what the admin asked for: once it is made, the platform picker must
 * show it after every server answer, and the server must end up storing it, whatever order the server
 * answers the saves in. Each stored save makes the server broadcast PrefillDefaultsChanged, and the
 * page reads its defaults again. The shipped prefill page is drawn on a hook store; the test reads the
 * platform list the picker is handed and picks through the picker's own change prop, with every save
 * held until the test answers it.
 */

const mountPage = async () => {
  const page = await mountPanel();
  return {
    ...page,
    shows: () => page.propsOf('PrefillCommandButtons').selectedOS.join('+'),
    pick: async (platforms) => {
      page.propsOf('PrefillCommandButtons').onSelectedOSChange(platforms);
      await page.settle();
    }
  };
};

const PICKS = [
  [['linux'], ['macos']],
  [['windows', 'linux'], ['linux'], ['windows', 'linux']]
];

test('the last platform list picked wins on screen and on the server, whichever save answers first', async () => {
  const wrong = [];
  for (const picks of PICKS) {
    for (const order of ordersOf(picks.map((_, at) => at))) {
      const page = await mountPage();
      for (const platforms of picks) await page.pick(platforms);
      const last = picks[picks.length - 1].join('+');
      const label = `picks ${picks.map((platforms) => platforms.join('+')).join(', ')}, saves answered in the order ${order.map((at) => `${picks[at].join('+')} (pick ${at + 1})`).join(', ')}`;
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
      const stored = page.server.stored.operatingSystems.join('+');
      if (stored !== last)
        wrong.push(`${label}: the server stores ${stored}, not the last pick ${last}`);
    }
  }
  assert.deepEqual(wrong, [], `an older platform pick won: ${wrong.join('; ')}`);
});
