// WCAG color math for the browser tests that read drawn colors: computed CSS colors arrive as
// `rgb()` or `rgba()` strings, see-through fills are blended down to the first solid one, and two
// solid colors give the WCAG 2 contrast ratio.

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
