import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * A scroll glide is decoration. When reduced motion turns on while one is under way, the next frame
 * puts the box where the glide was going and ends it, the same end a glide started under reduced
 * motion has, instead of moving it on for the rest of its 450 ms.
 */

// Same body as helpers.ts, so the test's matchMedia drives reduced motion.
const reducedMotionUrl = moduleUrl(
  "export const prefersReducedMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;"
);
const { glideScroll } = await import(
  await compileToUrl('../src/utils/scrollGlide.ts', {
    '@components/features/management/status-check/helpers': reducedMotionUrl
  })
);

test('a glide under way ends at its target on the first frame after reduced motion turns on', () => {
  let reduceMotion = false;
  let now = 0;
  const frames = [];
  const saved = {
    window: globalThis.window,
    requestAnimationFrame: globalThis.requestAnimationFrame,
    cancelAnimationFrame: globalThis.cancelAnimationFrame
  };
  globalThis.window = { matchMedia: () => ({ matches: reduceMotion }) };
  globalThis.requestAnimationFrame = (callback) => frames.push(callback);
  globalThis.cancelAnimationFrame = () => undefined;
  const nowDescriptor = Object.getOwnPropertyDescriptor(globalThis.performance, 'now');
  Object.defineProperty(globalThis.performance, 'now', { configurable: true, value: () => now });
  try {
    const owner = { scrollTop: 0 };
    let done = 0;
    glideScroll(owner, 900, () => {
      done += 1;
    });
    const runFrame = () => {
      now += 16;
      const callback = frames.shift();
      callback?.(now);
    };
    runFrame();
    const before = owner.scrollTop;
    assert.ok(before > 0 && before < 900, 'the glide is under way');

    reduceMotion = true;
    runFrame();
    const moves = [];
    while (frames.length > 0) {
      runFrame();
      moves.push(owner.scrollTop);
    }

    assert.deepEqual(
      { at: owner.scrollTop, done, framesAfter: moves.length },
      { at: 900, done: 1, framesAfter: 0 },
      `after reduced motion turned on the glide was at ${owner.scrollTop}, ended ${done} time(s) and ran ${moves.length} more frame(s)`
    );
  } finally {
    Object.assign(globalThis, saved);
    if (nowDescriptor) Object.defineProperty(globalThis.performance, 'now', nowDescriptor);
    else delete globalThis.performance.now;
  }
});
