import assert from 'node:assert/strict';
import test from 'node:test';
import { reconnectHub } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType } from './component-tree.mjs';
import { openDepotStep, SCANNING } from './pics-step.mjs';

/**
 * The setup depot step while another run holds the depot lock. A refused Generate leaves no
 * "operation in progress" box behind and offers no Retry that downloads from GitHub instead, and an
 * import that was started elsewhere keeps its success text until the step moves on, also when the
 * connection comes back in between.
 */

const TEXT = 'initialization.depotInit';
const IDLE = { steamKit2: { isRebuildRunning: false }, database: { totalMappings: 42 } };

/** Whether the step draws `text` where a person reads it. */
const shows = (step, text) =>
  elementsIn(step.drawOnce()).some(({ props: given }) => [given.children].flat().includes(text));

/** The depot step's choices on a server whose scan has ended by the second status read. */
const openChoices = async (t) => {
  const step = await openDepotStep(t, false);
  step.server.status = IDLE;
  return step;
};

const REFUSALS = {
  'the scan still runs': (request) =>
    request.resolve({ started: false, rebuildInProgress: true, requiresFullScan: false }),
  'a full scan is needed': (request) => request.resolve({ requiresFullScan: true }),
  'the request failed': (request) => request.reject(new Error('refused'))
};

test('a refused Generate leaves no operation-in-progress box', async (t) => {
  const left = [];
  for (const [name, refuse] of Object.entries(REFUSALS)) {
    const step = await openChoices(t);
    buttonLabeled(step.drawOnce(), `${TEXT}.generate`).props.onClick();
    await step.settle();
    await step.answer(step.held('status'), SCANNING);
    assert.equal(ofType(step.drawOnce(), 'LoadingSpinner').length, 1, 'the box shows the wait');

    refuse(step.held('generate')[0]);
    await step.settle();
    assert.equal(ofType(step.drawOnce(), 'Alert').length, 1, 'the refusal is shown');
    if (ofType(step.drawOnce(), 'LoadingSpinner').length > 0) left.push(name);
    step.close();
  }
  assert.deepEqual(left, [], `the box stays after Generate was refused: ${left.join('; ')}`);
});

test('a scan start that failed offers no Retry that starts a download', async (t) => {
  const downloaded = [];
  for (const [name, refuse] of Object.entries(REFUSALS)) {
    const step = await openChoices(t);
    await step.answer(step.held('status'), IDLE);
    buttonLabeled(step.drawOnce(), `${TEXT}.generate`).props.onClick();
    await step.settle();
    refuse(step.held('generate')[0]);
    await step.settle();
    assert.equal(ofType(step.drawOnce(), 'Alert').length, 1, 'the refusal is shown');

    buttonLabeled(step.drawOnce(), 'common.retry')?.props.onClick();
    await step.settle();
    if (step.held('download').length > 0) downloaded.push(name);
    step.close();
  }
  assert.deepEqual(downloaded, [], `Retry downloads from GitHub after: ${downloaded.join('; ')}`);
});

test('an import started elsewhere keeps its success text through a reconnect', async (t) => {
  const step = await openChoices(t);
  await step.answer(step.held('status'), SCANNING);
  step.hub.deliver('DepotMappingComplete', {
    scanMode: 'github',
    success: true,
    stageKey: 'signalr.depotMapping.github.complete',
    context: {}
  });
  await step.settle();
  await reconnectHub(step.hub, step);

  assert.equal(step.server.statusReads, 2, 'the reconnect reads the status again');
  assert.ok(shows(step, `${TEXT}.mappingsImportedSuccess`), 'the success text was cleared');
  await step.wait(2);
  assert.equal(step.server.completed, 1, 'the step moves on once');
  step.close();
});
