import assert from 'node:assert/strict';
import test from 'node:test';
import { burstPage, launchChain, mountDropdown } from './github-dropdown.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * When a firework of the GitHub menu reaches its end it bursts into sparks drawn on the page, which
 * fly and fade for 1.5 s. A reader who turns reduced motion on while those sparks are drawn sees
 * them go: whether the switch lands before the sparks' next frame or after it, no spark stays on the
 * page and none moves again. The page, its frames and its clock are the test's own, and every frame
 * is run by the test, never waited on.
 */

test('a firework burst already drawn goes when reduced motion turns on, in every order', () => {
  let burstsDrawn = 0;
  for (const order of ordersOf(['burst', 'reduce', 'frame'])) {
    const scene = burstPage();
    const page = mountDropdown(scene.bindings);
    scene.motion = page.motion;
    try {
      launchChain(page);
      let burstAt = null;
      let atReduce = null;
      for (const step of order) {
        if (step === 'burst') {
          const [flying] = page.fireworks();
          if (flying) {
            flying.props.onComplete(120, 200);
            burstAt = scene.clock.now;
            if (scene.sparks().length > 0) burstsDrawn += 1;
          }
        } else if (step === 'reduce') {
          scene.motion.reduced = true;
          page.shown();
          atReduce = scene.sparks().map((spark) => `${spark.style.left},${spark.style.top}`);
        } else {
          scene.runFrame();
        }
      }
      for (let frame = 0; frame < 5; frame += 1) {
        scene.runFrame();
        page.shown();
      }
      if (burstAt !== null) {
        assert.ok(
          scene.clock.now - burstAt < 1500,
          'the check ran past the sparks own 1.5 s life, so it proves nothing'
        );
      }
      const left = scene.sparks();
      const moved = left.filter(
        (spark, index) => atReduce?.[index] !== `${spark.style.left},${spark.style.top}`
      ).length;
      assert.equal(
        left.length,
        0,
        `order ${order.join('->')}: ${left.length} spark(s) still on the page ${scene.clock.now - (burstAt ?? 0)} ms after the burst with reduced motion on, ${moved} of them moved since it turned on`
      );
    } finally {
      page.unmount();
    }
  }
  assert.ok(burstsDrawn > 0, 'no order drew a burst, so this check reads nothing');
});
