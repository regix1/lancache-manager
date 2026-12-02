import assert from 'node:assert/strict';
import test from 'node:test';
import { mount } from './component-hooks.mjs';
import { elementsIn, passThrough } from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * A menu or picker taller than the room on the side it opens is cut to that room and scrolls,
 * rather than being pulled back over the control that opened it or hung past the viewport edge,
 * where a second tap meant to close it lands on one of its options. Checked for every panel that
 * places itself with its own `place` beside the shared anchored-panel hook: the multi-select
 * dropdown and the theme color picker. The hook stands in with one that runs the panel's own
 * placement (or the hook's shared one, for a panel that stops passing its own) on a measured space,
 * and applies the cut the way the hook does: the shared placement's cut on the panel itself, a
 * custom placement's cut through the height the panel draws from it.
 */

const HOOK = 'src/hooks/useAnchoredPanel.ts';
const { clampToViewport, MENU_GUTTER_PX } = await import(
  await compileToUrl('../src/utils/viewportClamp.ts')
);
const placeBelowAnchor = make(HOOK, 'placeBelowAnchor', { clampToViewport });
const PANEL_WIDTH = 250;

const anchorAt = (top, bottom, left = 200, right = 400) => ({
  top,
  bottom,
  left,
  right,
  width: right - left,
  height: bottom - top
});

/** The rooms the finding names, and one viewport shorter than the panel. */
const SPACES = [
  {
    label: 'viewport 600, trigger 250-280, panel 500',
    viewportHeight: 600,
    anchor: anchorAt(250, 280),
    panelHeight: 500
  },
  {
    label: 'viewport 400, trigger 150-180, panel 500',
    viewportHeight: 400,
    anchor: anchorAt(150, 180),
    panelHeight: 500
  }
];

const pixels = (value) =>
  typeof value === 'number' ? value : typeof value === 'string' ? Number.parseFloat(value) : NaN;

/** A stand-in for the hook that places the panel once on `space` and records what it was given. */
const placingHook = (space, seen) => (options) => {
  seen.options = options;
  const measured = {
    anchor: space.anchor,
    panelWidth: PANEL_WIDTH,
    panelHeight: space.panelHeight,
    viewportWidth: 1440,
    viewportHeight: space.viewportHeight,
    gutter: options.gutter
  };
  const placement = options.place
    ? options.place(measured)
    : placeBelowAnchor(measured, options.align ?? 'left', options.gap ?? 4);
  seen.placement = placement;
  return { present: true, closing: false, position: placement, anchorWidth: 200 };
};

/**
 * The box the panel ends up drawn in: from the placement's top, as tall as its content or the cut,
 * whichever is less.
 */
const drawnBox = (tree, seen, space) => {
  const panel = elementsIn(tree).find((el) => el.props?.ref === seen.options.panelRef);
  assert.ok(panel, 'the panel is drawn');
  const hookCut = seen.options.place ? undefined : seen.placement.availableHeight;
  const ownCut = pixels(panel.props.style?.maxHeight);
  const cut = Math.min(hookCut ?? Infinity, Number.isFinite(ownCut) ? ownCut : Infinity);
  const height = Math.min(space.panelHeight, cut);
  return { top: seen.placement.top, bottom: seen.placement.top + height };
};

const PANELS = [
  {
    label: 'the multi-select dropdown',
    file: 'src/components/ui/MultiSelectDropdown.tsx',
    name: 'MultiSelectDropdown',
    bindings: {
      memo: (component) => component,
      CustomScrollbar: passThrough,
      Tooltip: passThrough,
      useTranslation: () => ({ t: (key) => key })
    },
    props: {
      options: [
        { value: 'a', label: 'A' },
        { value: 'b', label: 'B' }
      ],
      values: [],
      onChange: () => undefined,
      placeholder: 'Pick'
    }
  },
  {
    label: 'the theme color picker',
    file: 'src/components/features/management/theme/ImprovedColorPicker.tsx',
    name: 'ImprovedColorPicker',
    bindings: {
      Tooltip: passThrough,
      useTranslation: () => ({ t: (key) => key }),
      readColorChannels: () => [255, 0, 0],
      hexToRgba: () => 'rgba(255, 0, 0, 1)'
    },
    props: { value: '#ff0000', onChange: () => undefined }
  }
];

test('a panel taller than the room on its side is cut to that room, never over its own trigger or past the viewport', () => {
  const broken = [];
  assert.ok(PANELS.length > 0, 'at least one panel places itself');
  for (const panel of PANELS) {
    for (const space of SPACES) {
      const seen = {};
      const { draw, unmount } = mount(panel.file, panel.name, {
        ...panel.bindings,
        createPortal: (node) => node,
        document: {
          body: {},
          addEventListener: () => undefined,
          removeEventListener: () => undefined
        },
        clampToViewport,
        placeBelowAnchor,
        MENU_GUTTER_PX,
        useAnchoredPanel: placingHook(space, seen)
      });
      try {
        const box = drawnBox(draw(panel.props), seen, space);
        const { anchor, viewportHeight } = space;
        // A panel placed to the side of its trigger (the color picker) shares no width with it.
        const { left } = seen.placement;
        const sharesWidth = left < anchor.right && left + PANEL_WIDTH > anchor.left;
        const overTrigger = sharesWidth && box.top < anchor.bottom && box.bottom > anchor.top;
        const pastEdge = box.top < 0 || box.bottom > viewportHeight;
        if (overTrigger || pastEdge) {
          broken.push(
            `${panel.label}, ${space.label}: drawn at ${Math.round(box.top)}-${Math.round(box.bottom)}${overTrigger ? `, over its trigger at ${anchor.top}-${anchor.bottom}` : ''}${pastEdge ? `, past the viewport's 0-${viewportHeight}` : ''}`
          );
        }
      } finally {
        unmount();
      }
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
