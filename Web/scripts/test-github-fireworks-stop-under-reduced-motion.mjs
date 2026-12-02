import assert from 'node:assert/strict';
import test from 'node:test';
import { launchChain, mountDropdown } from './github-dropdown.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Opening the GitHub menu spins its icon and then launches three fireworks one after another. A
 * reader who turns reduced motion on while that chain runs sees it stop: whether the switch lands
 * while a firework flies, in the short gap before the next one, or after the next one has left, no
 * firework stays drawn and none launches afterwards.
 */

test('reduced motion turned on during the firework chain stops the chain in every order', () => {
  for (const order of ordersOf(['reduce', 'land', 'gap'])) {
    const page = mountDropdown();
    try {
      launchChain(page);
      assert.equal(
        page.fireworks().length,
        1,
        'the spin ending launched no firework, so this check reads nothing'
      );
      const afterReduce = [];
      let reduced = false;
      for (const step of order) {
        if (step === 'reduce') {
          page.motion.reduced = true;
          reduced = true;
        } else if (step === 'land') {
          // The flying firework reaches its end and bursts, as its own animation reports.
          const [flying] = page.fireworks();
          flying?.props.onComplete(120, 200);
        } else {
          // The short gap between one burst and the next launch runs out.
          page.timers.fireAll();
        }
        const drawn = page.fireworks().map((el) => el.props.direction);
        if (reduced) afterReduce.push(`${step}: ${drawn.join(',') || 'none'}`);
      }
      page.timers.fireAll();
      const left = page.fireworks().map((el) => el.props.direction);
      if (reduced) afterReduce.push(`end: ${left.join(',') || 'none'}`);
      assert.deepEqual(
        afterReduce.filter((line) => !line.endsWith(': none')),
        [],
        `order ${order.join('->')}: fireworks still drawn after reduced motion turned on (${afterReduce.join('; ')})`
      );
    } finally {
      page.unmount();
    }
  }
});
