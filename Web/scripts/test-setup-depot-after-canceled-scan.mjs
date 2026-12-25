import assert from 'node:assert/strict';
import test from 'node:test';
import { reconnectHub, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { mountCancelStep, openDepotStep, running, SCANNING } from './pics-step.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The setup wizard around a Steam scan the person canceled. The server answers the cancel at once and
 * ends the scan later, so the person is already on another step while the scan still holds the depot
 * lock. Back works there, and the depot step becomes usable when the scan has ended, whether or not
 * its event arrived. A download that is started again does not show the progress of the last one.
 */

const TEXT = 'initialization.depotInit';
const REFUSED = 'errors.conflict.duplicate';
const IDLE = { steamKit2: { isRebuildRunning: false }, database: { totalMappings: 42 } };
const SCAN_CANCELED = {
  scanMode: 'full',
  success: false,
  canceled: true,
  stageKey: 'signalr.depotMapping.canceled',
  context: {}
};
/** How long the step may take to notice that the scan has ended. */
const NOTICE_SECONDS = 10;

/** Every text the step hands a control or draws, wherever it stands. */
const shows = (step, text) =>
  elementsIn(step.drawOnce()).some(({ props: given }) =>
    Object.values(given).flat().includes(text)
  );

/** The handler of the step's Retry, on a button or on a box that takes one; null when it is off. */
const retryOf = (tree) => {
  const button = buttonLabeled(tree, 'common.retry');
  if (button) return button.props.disabled ? null : button.props.onClick;
  return elementsIn(tree).find(({ props }) => typeof props.onRetry === 'function')?.props.onRetry;
};

test('Back works after the Steam scan was canceled, in every order of its answer and its end', async () => {
  const off = [];
  for (const answer of ['stopped', 'already ended']) {
    for (const steps of ordersOf(['the cancel is answered', 'the scan ends'])) {
      const wizard = { backDisabled: false };
      const step = mountCancelStep(
        running,
        {},
        {
          onProcessingStateChange: (processing) => {
            wizard.backDisabled = processing;
          }
        }
      );
      step.cancelButton(step.shown()).props.onClick();
      assert.equal(wizard.backDisabled, true, 'Back is off while the scan runs');
      let left = false;
      for (const next of steps) {
        if (next === 'the scan ends') {
          step.setProgress({ ...running, isProcessing: false, status: 'canceled' });
          if (!left) step.shown();
          continue;
        }
        if (answer === 'stopped') step.pendingCancel().resolve();
        else
          step
            .pendingCancel()
            .reject(new ApiError({ message: 'gone', status: 404, kind: 'http', body: null }));
        await turns(4);
        assert.equal(step.wizardCancelCount(), 1, 'the wizard leaves the step');
        step.unmount();
        left = true;
      }
      if (wizard.backDisabled) off.push(`${answer}: ${steps.join(', then ')}`);
    }
  }
  assert.deepEqual(off, [], `Back stays off after the step was left: ${off.join('; ')}`);
});

test('a GitHub download refused by the ending scan can be started again', async (t) => {
  const stuck = [];
  const refusal = 'the download is refused';
  const read = 'the status read answers';
  const event = 'the canceled event arrives';
  for (const steps of ordersOf([refusal, read, event])) {
    const step = await openDepotStep(t, true);
    assert.equal(step.held('download').length, 1, 'the step starts the download by itself');
    for (const next of steps) {
      if (next === refusal) await step.refuse();
      else if (next === read) await step.answer(step.held('status'), SCANNING);
      else await step.deliver('DepotMappingComplete', SCAN_CANCELED);
    }
    // The server frees the depot lock only after the event.
    step.server.status = IDLE;
    await step.wait(NOTICE_SECONDS);

    const wrong = [];
    if (ofType(step.drawOnce(), 'LoadingSpinner').length > 0) wrong.push('the spinner stays');
    if (!shows(step, REFUSED)) wrong.push('the refusal is not shown');
    if (step.server.completed > 0) wrong.push('the step moved on without a download');
    const retry = retryOf(step.drawOnce());
    if (!retry) wrong.push('there is no Retry to press');
    if (wrong.length > 0) stuck.push(`${steps.join(', ')}: ${wrong.join(' and ')}`);
    else {
      retry();
      await step.settle();
      assert.equal(step.held('download').length, 1, 'Retry starts the download');
      assert.ok(shows(step, REFUSED), 'the refusal stays until the new download answers');
      await step.answer(step.held('download'), undefined);
      await step.wait(2);
      assert.equal(step.server.completed, 1, 'the finished download moves the wizard on');
    }
    step.close();
  }
  assert.deepEqual(stuck, [], `the download cannot be started: ${stuck.join('; ')}`);
});

test('the depot choices come back when the scan they waited for has ended', async (t) => {
  const waiting = `${TEXT}.operationInProgress`;
  const off = [];
  const endings = {
    'its event arrives': (step) => step.deliver('DepotMappingComplete', SCAN_CANCELED),
    'its event is lost': async () => undefined,
    'the connection was down at its end': (step) => reconnectHub(step.hub, step)
  };
  for (const [name, end] of Object.entries(endings)) {
    const step = await openDepotStep(t, false);
    await step.answer(step.held('status'), SCANNING);
    const choices = () =>
      ['download', 'generate'].map((label) => buttonLabeled(step.drawOnce(), `${TEXT}.${label}`));
    assert.ok(
      choices().every(({ props }) => props.disabled),
      'the choices are off while a scan runs'
    );

    step.server.status = IDLE;
    await end(step);
    await step.wait(NOTICE_SECONDS);

    const wrong = [];
    if (choices().some(({ props }) => props.disabled || props.loading))
      wrong.push('the choices are off');
    if (shows(step, waiting)) wrong.push('the step says an operation is in progress');
    if (step.server.completed > 0) wrong.push('the step moved on without a download');
    if (wrong.length > 0) off.push(`${name}: ${wrong.join(' and ')}`);
    step.close();
  }
  assert.deepEqual(off, [], `the step still waits for a scan that ended: ${off.join('; ')}`);
});

test('a download started again does not show the progress of the failed one', async (t) => {
  const step = await openDepotStep(t, false);
  step.server.status = IDLE;
  await step.answer(step.held('status'), IDLE);
  const press = async () => {
    buttonLabeled(step.drawOnce(), `${TEXT}.download`).props.onClick();
    await step.settle();
  };
  const percent = () => ofType(step.drawOnce(), 'ProgressBar').map(({ props }) => props.value);
  const progress = (percentComplete) =>
    step.deliver('DepotMappingProgress', {
      stageKey: 'signalr.depotMapping.github.downloading',
      context: {},
      percentComplete
    });

  await press();
  await progress(60);
  assert.deepEqual(percent(), [60], 'the first download shows its progress');
  await step.deliver('DepotMappingComplete', {
    ...SCAN_CANCELED,
    scanMode: 'github',
    canceled: false,
    stageKey: 'signalr.depotMapping.github.invalidJson'
  });
  await step.refuse();

  await press();
  const shown = percent().filter((value) => value > 0);
  await progress(5);
  assert.deepEqual(percent(), [5], 'the second download shows its own progress');
  step.close();
  assert.deepEqual(shown, [], `the new download starts at ${shown[0]} percent`);
});
