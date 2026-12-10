import assert from 'node:assert/strict';
import test from 'node:test';
import { drawCorruptionCard, spinnerIn } from './removal-managers.mjs';

/**
 * Management > Corruption, while a structural scan started elsewhere runs and while it is being
 * stopped. The page's own method choice is repeated-miss (its last results were a repeated-miss
 * scan), so only the scan's run says which method is at work. For the whole scan, the stop included,
 * the method selector shows structural and the spinner never describes a repeated-miss scan.
 *
 * The shipped Corruption card is drawn whole over the run list, with the shipped `useOperationBusy`.
 */

const REPEATED_MISS_SPINNER = 'management.corruption.scanningRepeatedMissMessage';
const METHOD_SELECTOR = 'management.corruption.methodAriaLabel';

test('a structural scan reads as structural on the Corruption card until its stop has ended', async () => {
  for (const status of ['running', 'canceling']) {
    const runs = [
      {
        id: 'structural-scan',
        type: 'corruption_detection',
        status,
        details: { operationId: 'structural-scan', detectionMethod: 'structural', scanMode: 'full' }
      }
    ];
    const tree = await drawCorruptionCard(runs);
    const selector = tree.find((element) => element.props.triggerAriaLabel === METHOD_SELECTOR);
    const spinner = spinnerIn(tree);
    assert.ok(selector, 'the card drew no method selector');
    assert.ok(spinner, `the card drew no scan spinner while the scan was ${status}`);
    assert.deepEqual(
      {
        selector: selector.props.value,
        spinnerReadsRepeatedMiss: spinner.props.message === REPEATED_MISS_SPINNER
      },
      { selector: 'structural', spinnerReadsRepeatedMiss: false },
      `with the structural scan ${status}, the card described a repeated-miss scan`
    );
  }
});
