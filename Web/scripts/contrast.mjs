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

/** The WCAG contrast ratio of two solid `{ r, g, b }` colors, to two decimals. */
export const contrastRatio = (one, two) => {
  const [light, dark] = [luminance(one), luminance(two)].sort((a, b) => b - a);
  return Math.round(((light + 0.05) / (dark + 0.05)) * 100) / 100;
};
