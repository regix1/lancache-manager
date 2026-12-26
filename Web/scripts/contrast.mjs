import assert from 'node:assert/strict';
import { openTab } from './tab-page.mjs';
import { settle } from './transpile-module.mjs';

// WCAG color math for the browser tests that read drawn colors: computed CSS colors arrive as
// `rgb()` or `rgba()` strings, see-through fills are blended down to the first solid one, and two
// solid colors give the WCAG 2 contrast ratio. `checkContrast` reads every text of a part of the app.

/** The `{ r, g, b, a }` of a computed `rgb(...)` or `rgba(...)` color string. */
export const rgbOf = (value) => {
  const parts = value
    .match(/rgba?\(([^)]+)\)/)[1]
    .split(/[\s,/]+/)
    .filter(Boolean)
    .map(Number);
  return { r: parts[0], g: parts[1], b: parts[2], a: parts.length > 3 ? parts[3] : 1 };
};

/**
 * Resolves CSS custom property color tokens inside the browser page by probing a temporary element.
 * Pass directly to `page.evaluate(resolveTokens, tokenNames)`.
 */
export const resolveTokens = (tokenNames) => {
  const probe = globalThis.document.createElement('span');
  globalThis.document.body.appendChild(probe);
  const resolved = {};
  try {
    for (const name of tokenNames) {
      probe.style.color = '';
      probe.style.color = `var(${name})`;
      resolved[name] = globalThis.getComputedStyle(probe).color;
    }
  } finally {
    probe.remove();
  }
  return resolved;
};

/**
 * The solid color a reader sees through `fills`, the computed fills from the drawn element out to
 * its first solid ancestor (innermost first), over a white page when none of them is solid.
 */
export const flatten = (fills) =>
  fills
    .map(rgbOf)
    .reverse()
    .reduce(
      (under, top) => ({
        r: top.r * top.a + under.r * (1 - top.a),
        g: top.g * top.a + under.g * (1 - top.a),
        b: top.b * top.a + under.b * (1 - top.a),
        a: 1
      }),
      { r: 255, g: 255, b: 255, a: 1 }
    );

const luminance = ({ r, g, b }) => {
  const channel = (value) => {
    const scaled = value / 255;
    return scaled <= 0.03928 ? scaled / 12.92 : ((scaled + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
};

/** The WCAG AA contrast ratio body text must reach against its fill. */
export const MIN_CONTRAST = 4.5;

/** The WCAG contrast ratio of two solid `{ r, g, b }` colors, to two decimals. */
export const contrastRatio = (one, two) => {
  const [light, dark] = [luminance(one), luminance(two)].sort((a, b) => b - a);
  return Math.round(((light + 0.05) / (dark + 0.05)) * 100) / 100;
};

/**
 * Takes a picture of the element whose box in the window is `box`, rounded outward to whole CSS
 * pixels, with a band of `ring` CSS pixels of ground around it. Decodes it in the page (Node has no
 * PNG decoder here), takes the band's most common color as the card, and returns the WCAG contrast
 * of the element's pixel that stands out most from it.
 */
export const strongestPixel = async (page, { x, y, width, height }, ring) => {
  const [left, top] = [Math.floor(x), Math.floor(y)];
  const clip = {
    x: left - ring,
    y: top - ring,
    width: Math.ceil(x + width) - left + 2 * ring,
    height: Math.ceil(y + height) - top + 2 * ring
  };
  const shot = (await page.screenshot({ clip })).toString('base64');
  const { card, inner } = await page.evaluate(
    async ({ png, ringPx }) => {
      const band = ringPx * globalThis.devicePixelRatio;
      const image = new globalThis.Image();
      image.src = `data:image/png;base64,${png}`;
      await image.decode();
      const canvas = globalThis.document.createElement('canvas');
      canvas.width = image.width;
      canvas.height = image.height;
      const drawing = canvas.getContext('2d');
      drawing.drawImage(image, 0, 0);
      const pixels = drawing.getImageData(0, 0, image.width, image.height).data;
      const counts = new Map();
      const inside = [];
      for (let y = 0; y < image.height; y += 1) {
        for (let x = 0; x < image.width; x += 1) {
          const at = (y * image.width + x) * 4;
          const rgb = [pixels[at], pixels[at + 1], pixels[at + 2]];
          if (x >= band && y >= band && x < image.width - band && y < image.height - band) {
            inside.push(rgb);
          } else {
            const key = rgb.join(',');
            counts.set(key, (counts.get(key) ?? 0) + 1);
          }
        }
      }
      return {
        card: [...counts.entries()]
          .sort((a, b) => b[1] - a[1])[0][0]
          .split(',')
          .map(Number),
        inner: inside
      };
    },
    { png: shot, ringPx: ring }
  );
  const color = ([r, g, b]) => ({ r, g, b });
  // Rounding keeps order, so the highest rounded ratio is the rounded highest ratio.
  const ratio = Math.max(1, ...inner.map((rgb) => contrastRatio(color(rgb), color(card))));
  return { ratio, card: `rgb(${card.join(', ')})` };
};

const THEMES = ['dark-default', 'light-default'];
const WIDTHS = [1440, 390];
/** Screen pixels for each CSS pixel, so that a letter's stroke is wide enough to show its color. */
const SCALE = 3;
/** The band around a text that shows only the ground the text stands on. */
const RING_PX = 2;
/** What `readContrasts` never reads: a text only a screen reader gets, and a control switched off. */
const NOT_READ = '.sr-only, [inert], :disabled, [aria-disabled="true"]';

/**
 * Runs in the page: returns the text number `at` drawn inside `scope` with the box of its part that
 * shows; `null` past the last one. Scrolls to a text that is covered or that does not show whole with
 * `ring` pixels around it, and to no other: a menu closes when its button is scrolled out of the
 * window. A hidden text and one in an element that `skip` (a selector) matches have no box. With
 * `boxless`, a text whose own element has no box, as the words of the shared Button, is read too.
 */
const textAt = (scope, { at, skip, boxless, ring }) => {
  const document = globalThis.document;
  const walker = document.createTreeWalker(scope, globalThis.NodeFilter.SHOW_TEXT);
  let node = walker.nextNode();
  for (let count = 0; node; node = walker.nextNode()) {
    if (!node.textContent.trim()) continue;
    if (count === at) break;
    count += 1;
  }
  if (!node) return null;
  let holder = node.parentElement;
  while (boxless && globalThis.getComputedStyle(holder).display === 'contents') {
    holder = holder.parentElement;
  }
  const text = node.textContent.trim();
  if (
    !holder.checkVisibility({ opacityProperty: true, visibilityProperty: true }) ||
    holder.closest(skip)
  )
    return { text, box: null };
  const range = document.createRange();
  range.selectNodeContents(node);
  const words = range.getBoundingClientRect();
  const inWindow = words.top >= ring && words.bottom <= globalThis.innerHeight - ring;
  const onTop = [
    [words.left + 1, words.top + 1],
    [words.right - 1, words.bottom - 1]
  ].every(([x, y]) => holder.contains(document.elementFromPoint(x, y)));
  if (!inWindow || !onTop) holder.scrollIntoView({ block: 'center', inline: 'nearest' });
  let { left, top, right, bottom } = range.getBoundingClientRect();
  for (let around = holder; around; around = around.parentElement) {
    if (globalThis.getComputedStyle(around).overflowX === 'visible') continue;
    const edge = around.getBoundingClientRect();
    left = Math.max(left, edge.left);
    top = Math.max(top, edge.top);
    right = Math.min(right, edge.right);
    bottom = Math.min(bottom, edge.bottom);
  }
  const box = { x: left, y: top, width: right - left, height: bottom - top };
  return { text, box: box.width > 1 && box.height > 1 ? box : null };
};

/**
 * Every text drawn in the elements `scopes` finds, with its contrast to the ground around it, apart
 * from the texts in elements `skip` (a selector) matches; `boxless` as in `textAt`. Fails when it
 * finds none to read.
 */
export const readContrasts = async (page, scopes, { skip, boxless = false } = {}) => {
  await scopes.filter({ visible: true }).first().waitFor();
  await page.mouse.move(0, 0);
  await page.evaluate(settle);
  const never = skip ? `${NOT_READ}, ${skip}` : NOT_READ;
  const read = [];
  for (const scope of await scopes.filter({ visible: true }).all()) {
    for (let at = 0; ; at += 1) {
      const found = await scope.evaluate(textAt, { at, skip: never, boxless, ring: RING_PX });
      if (!found) break;
      if (!found.box) continue;
      const { ratio } = await strongestPixel(page, found.box, RING_PX);
      read.push({ text: found.text, ratio });
    }
  }
  assert.ok(read.length > 0, 'no text could be read');
  return read;
};

/**
 * Opens `target(theme)` (`openTab`'s options) in each of `themes` (by default the dark and the light
 * one) at each of `widths` (by default a wide window and a phone), brings the texts on the screen
 * with `open`, and reads the elements `scope(page)` finds. Fails with every text that stands out
 * from its background by less than `MIN_CONTRAST`, and when one of `texts` is not among those read.
 * A text in an element that `skip` (a selector) matches is not read, and the words of the shared
 * Button only with `boxless`.
 */
export const checkContrast = async (
  browser,
  { target, open, scope, texts, themes = THEMES, widths = WIDTHS, skip, boxless }
) => {
  const weak = [];
  for (const theme of themes) {
    for (const width of widths) {
      const at = `${theme}, ${width} px`;
      const { stored, ...options } = target(theme);
      const { context, page } = await openTab(browser, {
        width,
        deviceScaleFactor: SCALE,
        language: 'en',
        stored: { lancache_selected_theme: theme, ...stored },
        ...options
      });
      try {
        await open?.(page);
        await scope(page).filter({ visible: true }).first().waitFor();
        const shown = await page.evaluate(() => ({
          width: globalThis.innerWidth,
          theme: globalThis.document.documentElement.dataset.themeId
        }));
        assert.deepEqual(shown, { width, theme }, at);
        const read = await readContrasts(page, scope(page), { skip, boxless });
        const drawn = read.map((entry) => entry.text);
        for (const text of texts) {
          const among = `among ${drawn.join(' | ')}`;
          assert.ok(drawn.includes(text), `${at}: "${text}" is on the screen, ${among}`);
        }
        weak.push(
          ...read
            .filter(({ ratio }) => ratio < MIN_CONTRAST)
            .map(({ text, ratio }) => `${at}: "${text}" reads at ${ratio} to 1`)
        );
      } finally {
        await context.close();
      }
    }
  }
  assert.deepEqual(weak, [], weak.join('\n'));
};

/** Hue (0-360), saturation (0-100), and brightness (0-100) of a computed `rgb(...)` color string. */
export const toHsb = (rgb) => {
  const parsed = rgbOf(rgb);
  const r = parsed.r / 255;
  const g = parsed.g / 255;
  const b = parsed.b / 255;
  const max = Math.max(r, g, b);
  const min = Math.min(r, g, b);
  const delta = max - min;
  const s = max === 0 ? 0 : (delta / max) * 100;
  const brightness = max * 100;
  let h = 0;
  if (delta !== 0) {
    if (max === r) h = 60 * (((g - b) / delta) % 6);
    else if (max === g) h = 60 * ((b - r) / delta + 2);
    else h = 60 * ((r - g) / delta + 4);
  }
  if (h < 0) h += 360;
  return { h, s, b: brightness };
};
