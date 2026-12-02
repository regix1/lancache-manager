import assert from 'node:assert/strict';
import test from 'node:test';
import { mount } from './component-hooks.mjs';
import { passThrough } from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * On a screen too narrow for the theme color picker on either side of its swatch, the picker
 * opens below or above the swatch, cut to the room there, rather than being pulled back onto
 * the screen on top of the swatch that opened it.
 */

const { clampToViewport, MENU_GUTTER_PX } = await import(
  await compileToUrl('../src/utils/viewportClamp.ts')
);
const placeBelowAnchor = make('src/hooks/useAnchoredPanel.ts', 'placeBelowAnchor', {
  clampToViewport
});

/** The picker's own placement, read from the options it hands the anchored-panel hook. */
const pickerPlacement = () => {
  const seen = {};
  const { draw, unmount } = mount(
    'src/components/features/management/theme/ImprovedColorPicker.tsx',
    'ImprovedColorPicker',
    {
      Tooltip: passThrough,
      useTranslation: () => ({ t: (key) => key }),
      readColorChannels: () => [255, 0, 0],
      hexToRgba: () => 'rgba(255, 0, 0, 1)',
      clampToViewport,
      MENU_GUTTER_PX,
      placeBelowAnchor,
      useAnchoredPanel: (options) => {
        seen.place = options.place;
        return {
          present: false,
          closing: false,
          position: { top: 0, left: 0, openUpward: false },
          anchorWidth: 0
        };
      }
    }
  );
  try {
    draw({ value: '#ff0000', onChange: () => undefined });
  } finally {
    unmount();
  }
  return seen.place;
};

const SWATCH = { top: 300, bottom: 332, left: 100, right: 148, width: 48, height: 32 };

test('a color picker with no room beside its swatch opens below or above it, cut to that room', () => {
  const place = pickerPlacement();
  const space = {
    anchor: SWATCH,
    panelWidth: 250,
    panelHeight: 500,
    viewportWidth: 390,
    viewportHeight: 700,
    gutter: MENU_GUTTER_PX
  };
  const placement = place(space);
  const height = Math.min(space.panelHeight, placement.availableHeight ?? Infinity);
  const sharesWidth =
    placement.left < SWATCH.right && placement.left + space.panelWidth > SWATCH.left;
  const sharesHeight = placement.top < SWATCH.bottom && placement.top + height > SWATCH.top;
  assert.ok(
    !(sharesWidth && sharesHeight),
    `the picker is drawn at ${placement.left}x${placement.top} (${space.panelWidth}x${height}), over its swatch at ${SWATCH.left}-${SWATCH.right}x${SWATCH.top}-${SWATCH.bottom}`
  );
  assert.ok(
    placement.top >= 0 && placement.top + height <= space.viewportHeight,
    `the picker runs past the viewport: ${placement.top}-${placement.top + height} of 0-${space.viewportHeight}`
  );
});
