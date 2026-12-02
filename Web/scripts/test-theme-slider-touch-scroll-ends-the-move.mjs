import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountThemeSlider, SLIDER_STOPS, touch } from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Themes on a phone: a touch that lands on the theme slider and then turns into a
 * page scroll ends with the browser's pointercancel, not a pointer release. After that the slider
 * follows a theme put on screen by a sync, and leaving the slider (blur) saves nothing, since the
 * person never released on a stop. The cancel and the sync land in either order.
 */

const START = 'slate-mid';
const SYNCED = 'light-default';

test('a touch on the theme slider that turns into a page scroll ends the move, in either order with a sync', async () => {
  const broken = [];
  const steps = [
    {
      name: 'the touch turns into a page scroll (pointercancel)',
      run: (view) => {
        const { on } = view.input();
        // React passes a pointercancel to the input's onPointerCancel; an input with none drops it.
        on.onPointerCancel?.(touch(1.02));
      }
    },
    {
      name: `a sync puts ${SYNCED} on screen`,
      run: (view) => {
        view.props.activeThemeId = SYNCED;
        view.props.activeTheme = SLIDER_STOPS[2];
      }
    }
  ];
  for (const order of ordersOf(steps)) {
    const view = mountThemeSlider(START);
    const label = order.map((step) => step.name).join(' then ');
    try {
      await view.settle();
      let { on } = view.input();
      on.onPointerDown(touch(1));
      ({ on } = view.input());
      // The finger drifts a little along the track before the browser takes the gesture as a scroll.
      on.onChange(touch(1.02));
      for (const step of order) {
        step.run(view);
        await view.settle();
      }
      const { thumb } = await view.settle();
      if (thumb !== SYNCED) {
        broken.push(`${label}: the slider thumb stays on ${thumb} while ${SYNCED} is on screen`);
      }
      view.input().on.onBlur(touch(1.02));
      await turns(2);
      if (view.commits.length > 0) {
        broken.push(
          `${label}, then the slider loses focus: it saved ${view.commits.join(', ')} over ${SYNCED}, though no stop was released`
        );
      }
    } finally {
      view.unmount();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
