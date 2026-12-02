import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountThemeSlider, SLIDER_STOPS } from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On Management > Themes a user releases the theme slider on one stop, then on another before the
 * first save answers. When the first save succeeds and the second fails, the page shows the first
 * theme, so the slider's thumb and its name must point at that theme too, without waiting for the
 * slider to lose focus. The parent here behaves like ThemeManager: a save that succeeds repaints its
 * theme and moves the active theme; one that fails changes nothing. Both answers are held, and the
 * test runs them in either order.
 */

const stops = SLIDER_STOPS;

const mountManagedSlider = () => {
  const page = { painted: stops[0].meta.id, commits: [] };
  const view = mountThemeSlider(stops[0].meta.id);
  const { props, unmount } = view;
  props.onScrub = (theme) => {
    page.painted = theme.meta.id;
  };
  props.onCommit = (themeId) => {
    const answer = deferred();
    page.commits.push({ themeId, answer });
    return answer.promise.then((saved) => {
      if (saved) applied(themeId);
      return saved;
    });
  };
  // What ThemeManager does when a theme is applied: a save of this page, or another window's
  // choice arriving over the socket
  const applied = (themeId) => {
    page.painted = themeId;
    props.activeThemeId = themeId;
    props.activeTheme = stops.find((entry) => entry.meta.id === themeId);
  };
  const drawn = () => {
    const { slider, thumb, elements } = view.input();
    const label = elements.find(
      (el) =>
        typeof el.props?.className === 'string' &&
        el.props.className.split(' ').includes('theme-slider-value')
    );
    assert.ok(label, 'ThemeSlider must draw the name of the theme under the thumb');
    return { slider, thumb, name: label.props.children };
  };
  return { page, drawn, applied, unmount };
};

test('a theme applied while the user drags the slider leaves the thumb under the pointer, and the release saves that stop', async () => {
  const { page, drawn, applied, unmount } = mountManagedSlider();
  try {
    drawn().slider.onPointerDown();
    drawn().slider.onChange(2);
    drawn();

    // Another window applies slate-mid while the pointer still holds the thumb on light-default.
    applied('slate-mid');
    drawn();
    await turns(6);
    drawn();
    const held = drawn();
    assert.equal(
      held.thumb,
      'light-default',
      `a theme applied mid-drag moved the thumb from under the pointer to ${held.thumb}`
    );

    held.slider.onPointerUp();
    await turns(2);
    drawn();
    const saved = page.commits.map((commit) => commit.themeId);
    assert.deepEqual(
      saved,
      ['light-default'],
      `releasing the thumb on light-default saved [${saved.join(', ')}] instead`
    );
  } finally {
    unmount();
  }
});

test('after an older theme save succeeds and a newer one fails, the slider names the theme the page shows', async () => {
  const answers = [
    { label: 'the older save (slate-mid) succeeds', commit: 0, saved: true },
    { label: 'the newer save (light-default) fails', commit: 1, saved: false }
  ];
  for (const order of ordersOf(answers)) {
    const { page, drawn, unmount } = mountManagedSlider();
    try {
      drawn().slider.onChange(1);
      drawn().slider.onPointerUp();
      drawn().slider.onChange(2);
      drawn().slider.onPointerUp();
      assert.deepEqual(
        page.commits.map((commit) => commit.themeId),
        ['slate-mid', 'light-default'],
        'two releases must start one save each'
      );

      // The page draws again after each answer, and again after an effect sets state.
      for (const step of order) {
        page.commits[step.commit].answer.resolve(step.saved);
        await turns(6);
        drawn();
      }
      drawn();

      const shown = drawn();
      const when = order.map((step) => step.label).join(', then ');
      assert.equal(page.painted, 'slate-mid', `${when}: the page must show the saved theme`);
      assert.equal(
        shown.thumb,
        page.painted,
        `${when}: the slider thumb points at ${shown.thumb} while the page shows ${page.painted}`
      );
      assert.equal(
        shown.name,
        page.painted,
        `${when}: the slider names ${shown.name} while the page shows ${page.painted}`
      );
    } finally {
      unmount();
    }
  }
});
