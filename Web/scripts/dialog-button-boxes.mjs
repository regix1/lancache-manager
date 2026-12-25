/**
 * Runs in the page: the box of each button in the open dialog, by its label, or null while the
 * dialog does not stand still. A dialog is drawn small and transparent some time before its entrance
 * starts (see `Modal.tsx`), so a dialog without a running animation can still be about to grow. Only
 * a fully opaque one has ended its entrance.
 */
const boxesAtRest = () => {
  const dialog = globalThis.document.querySelector('[role="dialog"]');
  if (!dialog || globalThis.getComputedStyle(dialog).opacity !== '1') return null;
  // A spinner turns without an end and moves no box.
  const moving = dialog
    .getAnimations({ subtree: true })
    .some(
      (animation) =>
        animation.playState !== 'finished' &&
        animation.effect?.getComputedTiming().endTime !== Infinity
    );
  if (moving) return null;
  return Object.fromEntries(
    [...dialog.querySelectorAll('button')].map((button) => {
      const { x, y, width, height } = button.getBoundingClientRect();
      return [
        button.textContent.trim() || button.getAttribute('aria-label'),
        [x, y, width, height].map(Math.round)
      ];
    })
  );
};

/**
 * Waits until the open dialog of `page` stands still and returns the box of each of its buttons, by
 * label, as `[x, y, width, height]`. The boxes are read in the same step that finds the dialog still.
 */
export const dialogButtonBoxes = async (page) =>
  (await page.waitForFunction(boxesAtRest)).jsonValue();
