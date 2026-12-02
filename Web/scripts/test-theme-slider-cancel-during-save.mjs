import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { customTheme, mountThemeSlider, touch } from './theme-page.mjs';

/**
 * Management > Themes, the theme slider with a custom theme in force: a touch that turns into a page
 * scroll while an earlier release still saves never saves a second stop, and the page goes back to
 * the stop being saved.
 */

test('a touch turned into a scroll while an earlier release still saves saves no second stop', async () => {
  const view = mountThemeSlider('custom-ember');
  const scrubs = [];
  view.props.activeTheme = customTheme('custom-ember');
  view.props.onScrub = (theme) => scrubs.push(theme.meta.id);
  // The first save never answers, so it is still out when the second touch is canceled.
  view.props.onCommit = (themeId) => {
    view.commits.push(themeId);
    return new Promise(() => undefined);
  };
  try {
    await view.settle();
    view.input().on.onPointerDown(touch(0));
    view.input().on.onChange(touch(1));
    view.input().on.onPointerUp(touch(1));
    await view.settle();
    view.input().on.onPointerDown(touch(1));
    view.input().on.onChange(touch(2));
    view.input().on.onPointerCancel?.(touch(2));
    await view.settle();
    view.input().on.onBlur(touch(2));
    await turns(2);
    assert.deepEqual(view.commits, ['slate-mid'], 'only the released stop is saved');
    assert.equal(
      scrubs.at(-1),
      'slate-mid',
      'the page goes back to the stop being saved, not the one the scroll passed over'
    );
  } finally {
    view.unmount();
  }
});
