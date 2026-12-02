import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountThemeSlider, SLIDER_STOPS } from './theme-page.mjs';

/**
 * When a user commits a second theme stop while an earlier `onCommit` is still in flight, the
 * older commit resolving must not clear the newer commit's in-flight guard. The parent behaves as
 * Management > Themes does: a saved choice repaints that theme and becomes the active theme. Once
 * the newer commit fails, the slider names the theme the older one saved, and leaving the page
 * puts nothing back, since that theme is the saved one.
 */

const stops = SLIDER_STOPS;

const mountSlider = () => {
  const page = { painted: stops[0].meta.id, scrubbed: [], commits: [] };

  const view = mountThemeSlider(stops[0].meta.id);
  const { props, unmount } = view;
  props.onScrub = (theme) => {
    page.scrubbed.push(theme.meta.id);
    page.painted = theme.meta.id;
  };
  props.onCommit = (themeId) => {
    const gate = deferred();
    page.commits.push({ themeId, gate });
    return gate.promise.then((saved) => {
      if (saved) {
        page.painted = themeId;
        props.activeThemeId = themeId;
        props.activeTheme = stops.find((entry) => entry.meta.id === themeId);
      }
      return saved;
    });
  };

  const render = () => {
    const { slider, thumb, elements } = view.input();
    const label = elements.find(
      (el) =>
        typeof el.props?.className === 'string' &&
        el.props.className.split(' ').includes('theme-slider-value')
    );
    assert.ok(label, 'ThemeSlider must render the name of the theme under the thumb');
    return { slider, thumb, name: label.props.children };
  };

  // The page draws again after a saved choice changes its state, and once more after an effect
  // the new props start sets state
  const settle = () => {
    render();
    return render();
  };

  return { page, render, settle, unmount };
};

test('an older in-flight onCommit resolution does not clear state for a newer theme stop', async () => {
  const view = mountSlider();
  try {
    let { slider } = view.render();
    slider.onChange(1);
    ({ slider } = view.render());
    slider.onPointerUp();
    assert.equal(view.page.commits.length, 1);
    assert.equal(view.page.commits[0].themeId, 'slate-mid');

    ({ slider } = view.render());
    slider.onChange(2);
    ({ slider } = view.render());
    slider.onPointerUp();
    assert.equal(view.page.commits.length, 2);
    assert.equal(view.page.commits[1].themeId, 'light-default');

    // Older commit resolves while the newer commit for light-default is still in flight. A blur
    // that lands before the page draws again must not start a duplicate commit.
    view.page.commits[0].gate.resolve(true);
    await turns(4);
    slider.onBlur();
    assert.equal(
      view.page.commits.length,
      2,
      'older commit resolution must not clear the in-flight guard for the newer stop'
    );
    view.settle();

    // The newer commit fails: the page shows what the older one saved, and so must the slider.
    view.page.commits[1].gate.resolve(false);
    await turns(4);
    const shown = view.settle();
    assert.equal(view.page.painted, 'slate-mid', 'the page must show the saved theme');
    assert.equal(shown.thumb, 'slate-mid', 'the slider thumb must point at the saved theme');
    assert.equal(shown.name, 'slate-mid', 'the slider must name the saved theme');

    // Leaving the page puts nothing back: slate-mid is saved, and a rollback would repaint the
    // theme the user moved away from.
    const scrubbedBeforeUnmount = view.page.scrubbed.length;
    view.unmount();
    assert.equal(
      view.page.scrubbed.length,
      scrubbedBeforeUnmount,
      'leaving after the older save succeeded must not roll the page back'
    );
  } finally {
    view.unmount();
  }
});
