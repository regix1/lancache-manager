import assert from 'node:assert/strict';
import test from 'node:test';
import { SAVES, openCard } from './cache-settings-card.mjs';
import { elementsIn, ofType } from './component-tree.mjs';

/**
 * Management > Storage > Cache slice size. A pick in the dropdown saves at once. While that save is
 * out, the slice size control shows that it is busy (`aria-busy`), as the removal mode control beside
 * it does, so a second pick made then is not dropped with nothing on screen. Once the save answers,
 * the control is no longer busy.
 */

const SLICE_SIZE = SAVES.find((save) => save.save === 'setCacheSliceSize');

/** Whether the slice size dropdown, or a wrapper that holds it but not the removal mode control, is busy. */
const sliceSizeBusy = (tree) => {
  const [dropdown] = ofType(tree, 'EnhancedDropdown');
  assert.ok(dropdown, 'the card drew no slice size dropdown');
  const [removalMode] = ofType(tree, 'SegmentedControl');
  return elementsIn(tree).some((element) => {
    const inside = elementsIn(element);
    return (
      inside.includes(dropdown) &&
      !inside.includes(removalMode) &&
      element.props['aria-busy'] === true
    );
  });
};

test('the cache slice size control shows busy while its save is out', async () => {
  assert.ok(SLICE_SIZE, 'no slice size save was found');
  const card = openCard();
  card.page.drawOnce();
  await card.page.settle();
  await card.answer('getCacheSliceSize');
  await card.answer('getCacheRemovalMode');
  assert.equal(sliceSizeBusy(card.page.drawOnce()), false, 'the control is busy before any pick');

  await SLICE_SIZE.click(card.page);
  await card.page.settle();
  assert.ok(
    card.page.reads.some((entry) => entry.api === SLICE_SIZE.save),
    'the pick started no save'
  );
  assert.equal(
    sliceSizeBusy(card.page.drawOnce()),
    true,
    'while the slice size save is out, the control shows nothing (no aria-busy), so a second pick then is dropped with no sign on screen'
  );

  await card.answer(SLICE_SIZE.save);
  assert.equal(
    sliceSizeBusy(card.page.drawOnce()),
    false,
    'the control still shows busy after its save answered'
  );
  card.page.unmount();
});
