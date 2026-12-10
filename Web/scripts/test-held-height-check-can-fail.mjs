import assert from 'node:assert/strict';
import test from 'node:test';
import { runTestFile } from './run-test-file.mjs';

// The Service Analytics card's size check in test-downloads-page-cards-and-page-switch.mjs is the
// suite's guard on `useHeldHeight`, which holds the card's height while the person switches its
// tabs. A guard that still passes once the held height is gone guards nothing, so the check is run
// twice: as shipped, where it must pass, and with every page losing the held height
// (`held-height-off.mjs`), where it must fail. Opens the built app (run `npm run build` first).

const CHECK = 'test-downloads-page-cards-and-page-switch.mjs';
const HELD_HEIGHT_OFF = new URL('./held-height-off.mjs', import.meta.url).href;

test(
  'the Service Analytics card size check fails once the held height is gone',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () => {
    const shipped = runTestFile(CHECK);
    assert.equal(shipped.status, 0, `${CHECK} fails with the held height on:\n${shipped.output}`);
    const heldHeightOff = runTestFile(CHECK, {
      NODE_OPTIONS: `${process.env.NODE_OPTIONS ?? ''} --import=${HELD_HEIGHT_OFF}`.trim()
    });
    assert.notEqual(
      heldHeightOff.status,
      0,
      `${CHECK} still passes with the held height gone, so its card size check cannot fail:\n${heldHeightOff.output}`
    );
  }
);
