import assert from 'node:assert/strict';
import test from 'node:test';
import { mountThemeSlider, SLIDER_STOPS, touch } from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Themes on a phone. The first stop is on screen. The person drags the theme slider to
 * the second stop and lets go, so the page saves it. Then they touch the slider again and drag to
 * the third stop, and the browser ends that touch as a page scroll (pointercancel), which is never
 * a choice. Meanwhile the save of the second stop answers: the page paints that theme as it
 * answers (`applyThemeChoice` in `ThemeManager.tsx`) and names it as the theme in force on its next
 * draw. Whatever the order of the second touch, the drag, the save's answer, the page's draw and the
 * cancel, the page must end painting the theme the thumb names, the saved second stop. The slider
 * runs as it ships; the page around it is a stand-in that paints what the slider asks.
 */

const [FIRST, SAVED] = SLIDER_STOPS.map((stop) => stop.meta.id);
const STEPS = [
  'touch again',
  'drag to the third stop',
  'save answers',
  'page names the saved stop',
  'touch canceled'
];
// A drag follows its own touch, and the browser cancels a touch only after it moved.
const ORDERS = ordersOf(STEPS).filter(
  (order) =>
    order.indexOf('touch again') < order.indexOf('drag to the third stop') &&
    order.indexOf('drag to the third stop') < order.indexOf('touch canceled')
);

test('a touch canceled as a scroll around the answer of an earlier save leaves the saved theme painted', async () => {
  assert.ok(ORDERS.length > 0, 'no order was checked');
  const wrong = [];
  for (const order of ORDERS) {
    const view = mountThemeSlider(FIRST);
    const painted = [FIRST];
    let answerSave = null;
    view.props.onScrub = (theme) => painted.push(theme.meta.id);
    view.props.onCommit = (themeId) => {
      view.commits.push(themeId);
      return new Promise((resolve) => {
        answerSave = resolve;
      });
    };
    try {
      await view.settle();
      view.input().on.onPointerDown(touch(0));
      view.input().on.onChange(touch(1));
      view.input().on.onPointerUp(touch(1));
      await view.settle();
      assert.deepEqual(view.commits, [SAVED], `${order.join(', then ')}: the release did not save`);

      for (const step of order) {
        if (step === 'touch again') view.input().on.onPointerDown(touch(1));
        else if (step === 'drag to the third stop') view.input().on.onChange(touch(2));
        else if (step === 'save answers') {
          // The page paints the saved theme just before the save reports success.
          painted.push(SAVED);
          answerSave(true);
        } else if (step === 'page names the saved stop') {
          view.props.activeThemeId = SAVED;
          view.props.activeTheme = SLIDER_STOPS[1];
        } else view.input().on.onPointerCancel(touch(2));
        await view.settle();
      }

      const { thumb } = await view.settle();
      if (painted.at(-1) !== SAVED || thumb !== SAVED)
        wrong.push(
          `${order.join(', then ')}: the saved theme is ${SAVED}, the thumb names ${thumb} and the page paints ${painted.at(-1)}`
        );
    } finally {
      view.unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
