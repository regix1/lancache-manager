import assert from 'node:assert/strict';
import { contrastRatio, flatten, MIN_CONTRAST, rgbOf, strongestPixel } from './contrast.mjs';
import { eventRow, iso, themeAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// The Events page of the built app in the light theme, with running or ended events in all eight
// event colors. Each place stands on a pale tint of its event's color, and the event's name reads
// there at 4.5:1 or more. Needs a build and `PLAYWRIGHT_PATH`.

const THEME = 'light-default';
const COLORS = [1, 2, 3, 4, 5, 6, 7, 8];
/** Screen pixels for each CSS pixel, so that a letter's stroke is wide enough to show its color. */
const SCALE = 3;
/** The band around a name that shows only the ground the name stands on. */
const RING_PX = 2;
/** The element that holds an event's name, in each place that tints itself with the event's color. */
const PLACES = {
  'a calendar bar': '.event-span-label',
  "a day's list": '.calendar-day-popover-event .truncate',
  'the running events above the calendar': '.event-active-chip'
};
/** The end of the events, in seconds from now, and the places that show them. */
const EVENTS = {
  running: { ends: 2 * 86400, places: Object.keys(PLACES) },
  ended: { ends: -60, places: ['a calendar bar', "a day's list"] }
};

/**
 * Runs in the page: the name's color, and the fills under its middle from the top one down to the
 * first solid one, each as the first and last color of its gradient, with how solid each is drawn.
 */
const readName = (element) => {
  const opacityOf = (node) =>
    node ? Number(globalThis.getComputedStyle(node).opacity) * opacityOf(node.parentElement) : 1;
  const box = element.getBoundingClientRect();
  const under = globalThis.document.elementsFromPoint(
    box.left + box.width / 2,
    box.top + box.height / 2
  );
  const fills = under.map((node) => {
    const style = globalThis.getComputedStyle(node);
    const colors = style.backgroundImage.match(/rgba?\([^)]+\)/g) ?? [style.backgroundColor];
    return { colors: [colors[0], colors.at(-1)], opacity: opacityOf(node) };
  });
  return {
    onTop: under[0] === element,
    name: element.textContent.trim(),
    color: globalThis.getComputedStyle(element).color,
    opacity: opacityOf(element),
    fills
  };
};

/** `color` as it is drawn by an element of `opacity`. */
const drawn = (color, opacity) => {
  const { r, g, b, a } = rgbOf(color);
  return `rgba(${r}, ${g}, ${b}, ${a * opacity})`;
};

/** The lower contrast of a name, of the two ends of its fill. */
const contrastOf = ({ color, opacity, fills }) =>
  Math.min(
    ...[0, 1].map((end) => {
      const layers = fills.map((fill) => drawn(fill.colors[end], fill.opacity));
      const solid = layers.findIndex((layer) => rgbOf(layer).a === 1);
      const ground = layers.slice(0, solid + 1);
      // The layers that belong to the name's own element fade with it, so the name lies on the rest.
      const own = fills.findIndex((fill) => fill.opacity !== opacity);
      const behind = opacity === 1 ? ground : ground.slice(own);
      return contrastRatio(flatten([drawn(color, opacity), ...behind]), flatten(ground));
    })
  );

for (const [state, { ends, places }] of Object.entries(EVENTS))
  browserTest(`the names of ${state} events read in the light theme`, async (browser) => {
    const lowest = Object.fromEntries(places.map((place) => [place, new Map()]));
    // A week draws its first five events as bars, so the second order draws the other colors.
    for (const colors of [COLORS, COLORS.toReversed()]) {
      const events = colors.map((color, index) => ({
        ...eventRow(color, `LAN ${color}`, iso(-3 * 86400 + index * 60), iso(ends)),
        colorIndex: color
      }));
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_selected_theme: THEME },
        route: server(
          themeAnswers(THEME, {
            '/api/events': events,
            '/api/events/active': state === 'running' ? events : []
          })
        ),
        tab: 'events',
        shown: PLACES['a calendar bar']
      });
      try {
        for (const place of places) {
          if (place === "a day's list") {
            await page.locator('button.calendar-day-count').first().click();
            await page.locator(PLACES[place]).first().waitFor();
          }
          for (const name of await page.locator(PLACES[place]).all()) {
            await name.scrollIntoViewIfNeeded();
            await page.evaluate(settle);
            const look = await name.evaluate(readName);
            assert.ok(look.onTop, `${place}: something lies over "${look.name}"`);
            const color = Number(look.name.match(/\d+$/)[0]);
            const contrast = Math.min(contrastOf(look), lowest[place].get(color) ?? Infinity);
            lowest[place].set(color, contrast);
          }
        }
      } finally {
        await context.close();
      }
    }
    const pale = [];
    for (const [place, contrasts] of Object.entries(lowest)) {
      assert.deepEqual([...contrasts.keys()].sort(), COLORS, `${place}: the event colors read`);
      for (const [color, contrast] of contrasts)
        if (contrast < MIN_CONTRAST) pale.push(`${place}, event color ${color}: ${contrast}:1`);
    }
    assert.deepEqual(pale, [], pale.join('\n'));
  });

/**
 * Opens `tab` in the light theme with `events` running, and gives `read` the element `selector`
 * finds and the page.
 */
const readOn = async (browser, tab, selector, events, read) => {
  const { context, page } = await openTab(browser, {
    width: 1440,
    deviceScaleFactor: SCALE,
    language: 'en',
    stored: { lancache_selected_theme: THEME },
    route: server(themeAnswers(THEME, { '/api/events': events, '/api/events/active': events })),
    tab,
    shown: selector
  });
  try {
    const element = page.locator(selector).first();
    await element.scrollIntoViewIfNeeded();
    await page.evaluate(settle);
    return await read(element, page);
  } finally {
    await context.close();
  }
};

/** The contrast of a name with the ground around it, both as the screen shows them. */
const shownContrast = async (element, page) =>
  (await strongestPixel(page, await element.boundingBox(), RING_PX)).ratio;

browserTest("the name on a running event's frame reads in the light theme", async (browser) => {
  const pale = [];
  for (const color of COLORS) {
    const event = { ...eventRow(color, 'Harbor LAN', iso(-3600), iso(3600)), colorIndex: color };
    const name = '.event-frame-bar-name';
    const contrast = await readOn(browser, 'dashboard', name, [event], shownContrast);
    if (contrast < MIN_CONTRAST) pale.push(`event color ${color}: ${contrast}:1`);
  }
  assert.deepEqual(pale, [], pale.join('\n'));
});

browserTest("today's number in the calendar reads in the light theme", async (browser) => {
  const number = '.calendar-day-number--today';
  const look = await readOn(browser, 'events', number, [], (element) => element.evaluate(readName));
  assert.ok(look.onTop, 'something lies over the number');
  const contrast = contrastOf(look);
  assert.ok(contrast >= MIN_CONTRAST, `it reads at ${contrast}:1`);
});
