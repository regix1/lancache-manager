import assert from 'node:assert/strict';
import test from 'node:test';
import { mountThemeSlider, SLIDER_STOPS } from './theme-page.mjs';

/**
 * Management > Themes, the theme slider. A stop glide already traveling when the person turns on
 * reduced motion lands on its stop at the next frame instead of finishing its travel. And a stop
 * the slider has selected that carries no description draws no stand-in sentence under the slider.
 */

const FIRST = SLIDER_STOPS[0].meta.id;
const LAST_INDEX = SLIDER_STOPS.length - 1;

test('a stop glide already traveling when reduced motion turns on lands at once', () => {
  let reduced = false;
  let clock = 0;
  const frames = new Map();
  let nextFrame = 1;
  const view = mountThemeSlider(FIRST, {
    prefersReducedMotion: () => reduced,
    requestAnimationFrame: (callback) => {
      frames.set(nextFrame, callback);
      return nextFrame++;
    },
    cancelAnimationFrame: (id) => frames.delete(id),
    performance: { now: () => clock }
  });
  // One animation frame at `at` ms: every callback the slider asked for runs once.
  const frameAt = (at) => {
    clock = at;
    const due = [...frames.values()];
    frames.clear();
    for (const callback of due) callback(at);
  };
  try {
    view.input().on.onKeyDown({ key: 'End', preventDefault: () => undefined });
    frameAt(36);
    const gliding = view.input().value;
    assert.ok(gliding > 0 && gliding < LAST_INDEX, `the thumb glides (at ${gliding})`);
    reduced = true;
    frameAt(72);
    const after = view.input().value;
    assert.equal(
      after,
      LAST_INDEX,
      `reduced motion turned on during the glide, yet the next frame drew the thumb at ${after} on its way to stop ${LAST_INDEX}`
    );
  } finally {
    view.unmount();
  }
});

test('a selected stop with no description draws no stand-in sentence under the slider', () => {
  const selected = SLIDER_STOPS[1];
  assert.equal(selected.meta.description, undefined, 'the selected stop has no description');
  const view = mountThemeSlider(selected.meta.id);
  try {
    const hint = view
      .drawn()
      .find(
        (el) =>
          typeof el.props?.className === 'string' &&
          el.props.className.split(' ').includes('theme-slider-hint')
      );
    assert.ok(hint, 'the slider draws its hint line');
    const words = [hint.props.children].flat().filter((child) => typeof child === 'string');
    assert.deepEqual(
      words,
      [],
      `stop ${selected.meta.id} has no description, yet the line under the slider reads ${JSON.stringify(words)}`
    );
  } finally {
    view.unmount();
  }
});
