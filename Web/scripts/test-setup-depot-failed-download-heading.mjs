import assert from 'node:assert/strict';
import test from 'node:test';
import { buttonLabeled, errorAlertsIn, textsIn } from './component-tree.mjs';
import { openDepotStep } from './pics-step.mjs';

/**
 * The setup's GitHub download: after a failure the heading says so and no line says that something
 * is being fetched. A Retry keeps the reason on screen until its answer, under the running texts.
 */

const TEXT = 'initialization.depotInit';
const FAILED = {
  scanMode: 'github',
  success: false,
  canceled: false,
  stageKey: 'signalr.depotMapping.failed',
  context: {}
};
const HEADINGS = ['preparingDownload', 'downloadingMappings', 'downloadFailed', 'downloadComplete'];

test('a failed GitHub download is named in the heading until a Retry runs', async (t) => {
  const step = await openDepotStep(t, true);
  const shown = () => {
    const tree = step.drawOnce();
    const texts = textsIn(tree);
    return {
      heading: HEADINGS.filter((key) => texts.includes(`${TEXT}.${key}`)),
      fetching: texts.includes(`${TEXT}.fetchingDesc`),
      reason: errorAlertsIn(tree).flatMap(textsIn).includes(FAILED.stageKey)
    };
  };
  const fail = async () => {
    await step.deliver('DepotMappingComplete', FAILED);
    await step.refuse();
  };
  const running = { heading: ['downloadingMappings'], fetching: true };
  const failed = { heading: ['downloadFailed'], fetching: false, reason: true };
  try {
    assert.deepEqual(shown(), { ...running, reason: false }, 'the first download');
    await fail();
    assert.deepEqual(shown(), failed, 'the failed download');

    buttonLabeled(step.drawOnce(), 'common.retry').props.onClick();
    await step.settle();
    assert.deepEqual(shown(), { ...running, reason: true }, 'the Retry');
    await fail();
    assert.deepEqual(shown(), failed, 'the failed Retry');

    buttonLabeled(step.drawOnce(), 'common.retry').props.onClick();
    await step.settle();
    await step.answer(step.held('download'));
    assert.deepEqual(
      shown(),
      { heading: ['downloadComplete'], fetching: false, reason: false },
      'the finished Retry'
    );
  } finally {
    step.close();
  }
});
