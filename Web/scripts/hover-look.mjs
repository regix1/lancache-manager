// What a pointer resting on an item may change of it, read in the page by the browser tests of
// row and card hovers.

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
