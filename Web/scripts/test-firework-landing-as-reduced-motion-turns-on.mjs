import assert from 'node:assert/strict';
import test from 'node:test';
import { burstPage, launchChain, mountDropdown } from './github-dropdown.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A reader opens the GitHub menu, which plays a show of three fireworks, and turns reduced motion
 * on as the first firework reaches the end of its flight. The firework's last flight frame can run
 * just before the switch or just after it, while the rocket is still drawn. In either order, once
 * reduced motion is on no spark stays on the page and no further firework is launched. The page,
 * its frames, its clock and the chain's timers are the test's own, and every one is run by the
 * test, never waited on.
 */

const STEPS = ['reduced motion turns on', 'last flight frame'];

test('a firework landing as reduced motion turns on leaves no sparks and launches no more fireworks', () => {
  const broken = [];
  for (const order of ordersOf(STEPS)) {
    const scene = burstPage();
    const page = mountDropdown(scene.bindings);
    scene.motion = page.motion;
    try {
      launchChain(page);
      // The rocket in flight; its frame keeps running until its unmount is committed.
      const [flying] = page.fireworks();
      assert.ok(flying, 'opening the menu launched no firework');
      const startedAt = scene.clock.now;
      for (const step of order) {
        if (step === 'reduced motion turns on') {
          scene.motion.reduced = true;
          page.shown();
        } else {
          flying.props.onComplete(120, 200);
        }
      }
      // The chain's next launch comes due, and the page runs a few frames after each draw.
      for (let pass = 0; pass < 3; pass += 1) {
        page.timers.fireAll();
        page.shown();
        for (let frame = 0; frame < 5; frame += 1) scene.runFrame();
      }
      assert.ok(
        scene.clock.now - startedAt < 1500,
        'the check ran past the sparks own 1.5 s life, so it proves nothing'
      );
      const sparks = scene.sparks().length;
      const rockets = page.fireworks().length;
      if (sparks > 0 || rockets > 0)
        broken.push(
          `order ${order.join(' -> ')}: with reduced motion on, ${sparks} spark(s) still on the page and ${rockets} firework(s) drawn`
        );
    } finally {
      page.unmount();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
