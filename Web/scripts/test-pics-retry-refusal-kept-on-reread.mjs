import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { failed, mountRetryStep } from './pics-step.mjs';

/**
 * On a failed depot crawl the person presses Retry and the server refuses it because a crawl is
 * already running. The progress is then read again with no new run, as a SignalR reconnect does,
 * and the read hands the step a new object with the same content. That read is not a new run: the
 * Retry keeps showing busy while its request is out, and the refusal stays on screen once it lands.
 */

const REFUSAL = 'initialization.depotInit.operationInProgress';
const ORDERS = [
  'the progress is read again after the refusal',
  'the progress is read again while the Retry request is out'
];

const refusalShown = (tree) =>
  elementsIn(tree).some(
    (element) => element.props?.role === 'alert' && element.props.children === REFUSAL
  );

test('a progress read with no new run keeps the Retry busy and its refusal shown', async () => {
  const wrong = [];
  for (const order of ORDERS) {
    const box = { progress: failed };
    const step = mountRetryStep(box);
    step.retry().props.onClick();
    if (order === ORDERS[1]) {
      box.progress = { ...failed };
      await turns(3);
      if (step.retry().props.loading !== true)
        wrong.push(
          `${order}: Retry stopped showing busy and can be pressed again while its request is out`
        );
    }
    step.rebuild.resolve({ started: false, rebuildInProgress: true });
    await turns(3);
    if (order === ORDERS[0]) {
      box.progress = { ...failed };
      await turns(3);
    }
    if (!refusalShown(step.shown()))
      wrong.push(`${order}: the refusal "${REFUSAL}" is no longer shown`);
  }
  assert.deepEqual(
    wrong,
    [],
    `a progress read with no new run dropped the Retry's state: ${wrong.join('; ')}`
  );
});
