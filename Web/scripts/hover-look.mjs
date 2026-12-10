// What a pointer resting on an item may change of it, read in the page by the browser tests of
// row and card hovers.

import assert from 'node:assert/strict';
import { contrastRatio, flatten, MIN_CONTRAST, rgbOf, toHsb } from './contrast.mjs';
import { settle } from './transpile-module.mjs';

const TRANSITION_WAIT_MS = 350;

/**
 * Runs in the page: the fills from `node` out to its first solid ancestor, its top border color,
 * and the color of every drawn element inside it that holds text of its own, with `at`, its place
 * among the item's text tags, which names the same element in a later read.
 */
const readTargetLook = (node) => {
  const fills = [];
  for (let current = node; current; current = current.parentElement) {
    const background = globalThis.getComputedStyle(current).backgroundColor;
    const parts = background.match(/[\d.]+/g)?.map(Number) ?? [];
    const alpha = parts.length > 3 ? parts[3] : 1;
    if (alpha > 0) fills.push(background);
    if (alpha === 1) break;
  }
  const texts = [...node.querySelectorAll('span, p, li, h2, h3, div')]
    .map((child, at) => ({ child, at }))
    .filter(({ child }) => {
      const hasDirectText = [...child.childNodes].some(
        (childNode) => childNode.nodeType === 3 && childNode.textContent.trim().length > 0
      );
      return hasDirectText && child.getBoundingClientRect().width > 0;
    })
    .map(({ child, at }) => ({
      at,
      text: child.textContent.trim(),
      color: globalThis.getComputedStyle(child).color
    }));
  return {
    fills,
    border: globalThis.getComputedStyle(node).borderTopColor,
    texts
  };
};

export const rgbText = ({ r, g, b }) => `rgb(${Math.round(r)}, ${Math.round(g)}, ${Math.round(b)})`;

/**
 * The look of the item `locator` finds with the pointer away, then after `activate(box)` (by
 * default the pointer moved onto its center): both solid fills, their HSB brightness, both border
 * colors, and its texts in each state.
 */
export const measureHover = async (
  page,
  locator,
  activate = (box) => page.mouse.move(box.x + box.width / 2, box.y + box.height / 2)
) => {
  await page.mouse.move(10, 10);
  await page.evaluate(settle);
  await page.waitForTimeout(TRANSITION_WAIT_MS);
  await locator.scrollIntoViewIfNeeded();
  await page.evaluate(settle);
  const box = await locator.boundingBox();
  assert.ok(box, 'hovered element has no bounding box');
  const rest = await locator.evaluate(readTargetLook);
  await activate(box);
  await page.evaluate(settle);
  await page.waitForTimeout(TRANSITION_WAIT_MS);
  const hovered = await locator.evaluate(readTargetLook);
  const restBg = flatten(rest.fills);
  const hoverBg = flatten(hovered.fills);
  return {
    restBg,
    hoverBg,
    restBrightness: toHsb(rgbText(restBg)).b,
    hoverBrightness: toHsb(rgbText(hoverBg)).b,
    restBorder: rest.border,
    hoverBorder: hovered.border,
    restTexts: rest.texts,
    texts: hovered.texts
  };
};

/**
 * Lines naming `where` for each text of `measured` (a `measureHover` result) that reads at least
 * 4.5:1 on the rest fill and under 4.5:1 on the hover fill, or one line when the item holds no
 * text. A text already under the line at rest is not the hover's doing.
 */
export const hoverTextIssues = (where, measured) => {
  const { restBg, hoverBg, restTexts, texts } = measured;
  if (texts.length === 0) return [`${where}: no text found in the item`];
  const issues = [];
  for (const item of texts) {
    const atRest = restTexts.find((rest) => rest.at === item.at);
    const restRatio = atRest ? contrastRatio(rgbOf(atRest.color), restBg) : MIN_CONTRAST;
    const ratio = contrastRatio(rgbOf(item.color), hoverBg);
    if (restRatio >= MIN_CONTRAST && ratio < MIN_CONTRAST) {
      issues.push(
        `${where}: "${item.text}" reads ${ratio.toFixed(2)}:1 on the hover fill (rest ${restRatio.toFixed(2)}:1), below ${MIN_CONTRAST}:1`
      );
    }
  }
  return issues;
};

/**
 * Runs in the page: the fill a reader sees at (`x`, `y`), the backgrounds of the element there and
 * its ancestors laid over each other, and its HSB brightness in points.
 */
export const brightnessAt = ({ x, y }) => {
  const layers = [];
  for (
    let element = globalThis.document.elementFromPoint(x, y);
    element;
    element = element.parentElement
  ) {
    const [r, g, b, a = 1] = (
      globalThis.getComputedStyle(element).backgroundColor.match(/[\d.]+/g) ?? []
    ).map(Number);
    if (a > 0) layers.push([r, g, b, a]);
    if (a === 1) break;
  }
  const [red, green, blue] = layers.reduceRight(
    (under, [r, g, b, a]) => [
      r * a + under[0] * (1 - a),
      g * a + under[1] * (1 - a),
      b * a + under[2] * (1 - a)
    ],
    [255, 255, 255]
  );
  return (Math.max(red, green, blue) / 255) * 100;
};

/** Runs in the page: what of a card's look the pointer may change, read off its computed style. */
export const cardLook = (card) => {
  const style = globalThis.getComputedStyle(card);
  return {
    top: Math.round(card.getBoundingClientRect().top * 10) / 10,
    transform: style.transform,
    border: style.borderTopColor,
    shadow: style.boxShadow
  };
};
