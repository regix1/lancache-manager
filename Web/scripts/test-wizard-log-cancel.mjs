import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { ApiError } from './failure-attempt.mjs';
import { source, startWizard } from './log-processing-step.mjs';
import { findSoleNode } from './transpile-module.mjs';

/**
 * Cancel on the setup wizard's log step force stops the pass. A pass that saved its success just
 * before the stop still completes, so the "canceled" notice has to come from the completion event
 * (its `canceled` flag), never from the click, and a success must clear any notice.
 */

const handlerText = (name) =>
  findSoleNode(
    source,
    `${name} declaration`,
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
  ).getText(source);

test('the cancel click does not write the canceled notice', () => {
  assert.ok(
    !handlerText('handleCancelProcessing').includes('initialization.logProcessing.canceled'),
    'the notice comes from the completion event, not from the click'
  );
});

test('the cancel click leaves the step running until the pass reports its ending', () => {
  assert.ok(
    !handlerText('handleCancelProcessing').includes('setProcessing(false)'),
    'the completion event or the watchdog ends the running view, not the click'
  );
});

test("the watchdog reads the pass's own ending", () => {
  const watchdogEffect = findSoleNode(
    source,
    'watchdog effect',
    (node) =>
      ts.isCallExpression(node) &&
      node.getText(source).startsWith('useEffect(') &&
      node.getText(source).includes('const watchdog = setInterval')
  ).getText(source);
  assert.ok(watchdogEffect.includes('getTrackedOperation'), 'the run says how the pass ended');
  assert.ok(
    watchdogEffect.includes('initialization.logProcessing.canceled'),
    'a canceled run shows the canceled notice'
  );
});

test('a successful completion clears the notice', () => {
  const completion = handlerText('handleLogProcessingComplete');
  const successBranch = completion.slice(completion.indexOf('// Success case'));
  assert.ok(successBranch.includes('setNotice(null)'), 'a finished pass shows no notice');
});

test('a force stop whose completion event is lost shows the canceled notice', async () => {
  const wizard = await startWizard({ endingOnForceStop: 'canceled' });
  await wizard.forceStop();
  await wizard.advanceTo(40);
  const view = wizard.view();
  assert.ok(
    view.texts.includes('initialization.logProcessing.canceled'),
    'the canceled run is read before it is dropped'
  );
  assert.equal(view.spinner, false);
  wizard.dispose();
});

test('a force stop after the pass saved shows the completed view', async () => {
  const wizard = await startWizard({ endingOnForceStop: 'completed' });
  await wizard.forceStop();
  await wizard.advanceTo(40);
  assert.equal(wizard.view().continueButton, true);
  wizard.dispose();
});

test('a pass still saving its outcome is read again until it ends', async () => {
  const wizard = await startWizard({ endingOnForceStop: 'running' });
  await wizard.forceStop();
  await wizard.advanceTo(7);
  wizard.server.runs.set('op', { status: 'completed', endedAt: 7000 });
  await wizard.advanceTo(40);
  assert.equal(wizard.view().continueButton, true);
  wizard.dispose();
});

test('a lost completion event of a failed pass shows the failure notice', async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'failed', endedAt: 0 });
  await wizard.advanceTo(40);
  assert.ok(wizard.view().texts.includes('initialization.logProcessing.failedToProcess'));
  wizard.dispose();
});

test("a lost completion event of a pass a restart cut short shows the run's restart reason", async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', {
    status: 'failed',
    endedAt: 0,
    error: 'signalr.generic.interruptedByRestart'
  });
  await wizard.advanceTo(40);
  const view = wizard.view();
  assert.ok(view.texts.includes('translated signalr.generic.interruptedByRestart'));
  assert.ok(!view.texts.includes('initialization.logProcessing.failedToProcess'));
  wizard.dispose();
});

test("a lost completion event of a datasource failure shows the run's datasource line", async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', {
    status: 'failed',
    endedAt: 0,
    error: 'signalr.logProcessing.failedForDatasourceWithError',
    failedDatasource: 'alpha',
    databaseError: 'pool timed out'
  });
  await wizard.advanceTo(40);
  const view = wizard.view();
  assert.ok(
    view.texts.includes(
      'translated signalr.logProcessing.failedForDatasourceWithError {"datasource":"alpha"}'
    )
  );
  assert.ok(!view.texts.includes('initialization.logProcessing.failedToProcess'));
  wizard.dispose();
});

test('a lost completion event of a log folder that did not answer names the folder', async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', {
    status: 'failed',
    endedAt: 0,
    error: 'errors.logs.mountNotAnswering',
    context: { path: '/logs/nas' }
  });
  await wizard.advanceTo(40);
  assert.ok(
    wizard.view().texts.includes('translated errors.logs.mountNotAnswering {"path":"/logs/nas"}')
  );
  wizard.dispose();
});

test('a cancel that finds the run already gone shows no error', async () => {
  const wizard = await startWizard({ runGone: true });
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'canceled', endedAt: -60000 });
  await wizard.forceStop();
  assert.ok(
    !wizard.view().texts.includes('Operation not found or already completed'),
    'the run already ended, so there is nothing to report'
  );
  await wizard.advanceTo(10);
  assert.equal(wizard.view().spinner, false, 'the watchdog ends the step');
  wizard.dispose();
});

const NO_ANSWER = 'common.errors.changeNoAnswer';
const lostAnswers = {
  'a time-out': () => new DOMException('The operation timed out.', 'TimeoutError'),
  'a lost connection': () => new TypeError('Failed to fetch'),
  'a proxy 502': () =>
    new ApiError({ status: 502, kind: 'http', body: null, message: 'HTTP 502: Bad Gateway' })
};
for (const [name, lost] of Object.entries(lostAnswers)) {
  test(`a cancel that got no answer (${name}) says so and can be pressed again`, async () => {
    const wizard = await startWizard({ lostStop: lost() });
    await wizard.forceStop();
    const view = wizard.view();
    assert.ok(view.texts.includes(NO_ANSWER), `shown: ${JSON.stringify(view.texts)}`);
    assert.equal(view.spinner, true, 'the pass runs on');
    assert.deepEqual(wizard.cancelButton(), { loading: false }, 'Cancel cannot be pressed');

    await wizard.forceStop();
    assert.deepEqual(wizard.server.killed, ['op', 'op'], 'the second press sends no stop');
    wizard.dispose();
  });
}

test('a cancel the server refused shows the refusal and no lost answer', async () => {
  for (const [status, message] of [
    [500, 'HTTP 500: Internal Server Error'],
    [401, 'HTTP 401: Unauthorized']
  ]) {
    const wizard = await startWizard({
      lostStop: new ApiError({ status, kind: 'http', body: null, message })
    });
    await wizard.forceStop();
    const { texts } = wizard.view();
    assert.ok(texts.includes(message) && !texts.includes(NO_ANSWER), JSON.stringify(texts));
    wizard.dispose();
  }
});

const completions = {
  'the completion event': (wizard) =>
    wizard.emit('LogProcessingComplete', {
      operationId: 'op',
      success: true,
      canceled: false,
      entriesProcessed: 5,
      linesProcessed: 5
    }),
  'the completed progress event': (wizard) =>
    wizard.emit('LogProcessingProgress', {
      operationId: 'op',
      status: 'completed',
      percentComplete: 100,
      entriesSaved: 5,
      totalLines: 5
    }),
  'the check that replaces a lost event': async (wizard) => {
    wizard.server.processing = false;
    wizard.server.runs.set('op', { status: 'completed', endedAt: 0 });
    // The lost cancel makes the check read within seconds instead of after 30.
    await wizard.advanceTo(10);
  }
};
for (const [name, complete] of Object.entries(completions)) {
  test(`the message of a cancel without an answer goes when ${name} reports the completion`, async () => {
    const wizard = await startWizard({ lostStop: lostAnswers['a time-out']() });
    await wizard.forceStop();
    assert.ok(wizard.view().texts.includes(NO_ANSWER), 'the message is not shown');
    await complete(wizard);
    const view = wizard.view();
    assert.equal(view.continueButton, true, 'the step does not show the completion');
    assert.ok(!view.texts.includes(NO_ANSWER), 'the message stays after the completion');
    wizard.dispose();
  });
}

test('a lost completion event with no force stop shows Continue', async () => {
  const wizard = await startWizard({});
  await wizard.advanceTo(3);
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'completed', endedAt: 3000 });
  await wizard.advanceTo(45);
  assert.equal(wizard.view().continueButton, true);
  wizard.dispose();
});

test('a stale tick leaves a new pass running', async () => {
  const wizard = await startWizard({});
  const release = wizard.holdRunReads();
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'canceled', endedAt: 0 });
  // The tick at 30 seconds reads the idle status, and its run read stays out.
  await wizard.advanceTo(30);
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    canceled: true
  });
  wizard.server.processing = true;
  wizard.server.operationId = 'op2';
  await wizard.processAll();
  await release();
  const view = wizard.view();
  assert.equal(view.spinner, true, 'the new pass keeps its running view');
  assert.equal(view.processAllButton, false);
  assert.ok(!view.texts.includes('initialization.logProcessing.canceled'));
  wizard.dispose();
});

test("a stale tick keeps the completion event's failure message", async () => {
  const wizard = await startWizard({});
  const release = wizard.holdRunReads();
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'failed', endedAt: 0 });
  await wizard.advanceTo(30);
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    message: 'signalr.generic.interruptedByRestart'
  });
  await release();
  const view = wizard.view();
  assert.ok(view.texts.includes('translated signalr.generic.interruptedByRestart'));
  assert.ok(!view.texts.includes('initialization.logProcessing.failedToProcess'));
  wizard.dispose();
});

test('a pass that fails with an English sentence shows the localized failure notice', async () => {
  const wizard = await startWizard({});
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    message: 'Database unavailable'
  });
  const view = wizard.view();
  assert.ok(view.texts.includes('initialization.logProcessing.failedToProcess'));
  assert.ok(!view.texts.includes('Database unavailable'));
  wizard.dispose();
});

test('a pass that failed for a datasource shows its key with the values the server sends', async () => {
  const wizard = await startWizard({});
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    message: 'signalr.logProcessing.failedForDatasourceWithError',
    datasource: 'alpha',
    databaseError: 'pool timed out'
  });
  const view = wizard.view();
  assert.ok(
    view.texts.includes(
      'translated signalr.logProcessing.failedForDatasourceWithError {"datasource":"alpha"}'
    )
  );
  wizard.dispose();
});

test('a pass that failed with event context passes that context to the message key', async () => {
  const wizard = await startWizard({});
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    message: 'errors.logs.mountNotAnswering',
    context: { path: '/logs/alpha' }
  });
  const view = wizard.view();
  assert.ok(view.texts.includes('translated errors.logs.mountNotAnswering {"path":"/logs/alpha"}'));
  assert.ok(!view.texts.includes('initialization.logProcessing.failedToProcess'));
  wizard.dispose();
});

test('a pass a restart cut short shows its reason translated, not the key', async () => {
  const wizard = await startWizard({});
  // The restored ending sends the restart reason as a key in message.
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    message: 'signalr.generic.interruptedByRestart'
  });
  const view = wizard.view();
  assert.ok(view.texts.includes('translated signalr.generic.interruptedByRestart'));
  assert.ok(!view.texts.includes('signalr.generic.interruptedByRestart'));
  wizard.dispose();
});

test('a canceled pass shows the localized notice, not the English text the server sends', async () => {
  const wizard = await startWizard({});
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: false,
    canceled: true,
    message: 'Log processing was canceled'
  });
  const view = wizard.view();
  assert.ok(view.texts.includes('initialization.logProcessing.canceled'));
  assert.ok(!view.texts.includes('Log processing was canceled'));
  wizard.dispose();
});

test("another tab's pass does not replace the pass this step started", async () => {
  const wizard = await startWizard({});
  // This step's pass saved and its completion event was lost; another tab then started op2 and canceled it.
  wizard.server.runs.set('op', { status: 'completed', endedAt: 0 });
  wizard.server.runs.set('op2', { status: 'running', endedAt: 0 });
  wizard.server.operationId = 'op2';
  await wizard.advanceTo(30);
  wizard.server.processing = false;
  wizard.server.runs.set('op2', { status: 'canceled', endedAt: 30000 });
  await wizard.advanceTo(70);
  const view = wizard.view();
  assert.deepEqual(wizard.server.asked, ['op'], 'only the pass this step started is read');
  assert.equal(view.continueButton, true);
  assert.ok(!view.texts.includes('initialization.logProcessing.canceled'));
  wizard.dispose();
});

test("a pass that ended before the start answer returned is read by the start answer's id", async () => {
  const wizard = await startWizard({ processing: false });
  wizard.server.operationId = 'op2';
  wizard.server.runs.set('op2', { status: 'completed', endedAt: 0 });
  await wizard.processAll();
  await wizard.advanceTo(40);
  assert.deepEqual(wizard.server.asked, ['op2']);
  assert.equal(wizard.view().continueButton, true);
  wizard.dispose();
});

test("a pass waiting behind another tab's pass keeps its running view", async () => {
  const wizard = await startWizard({});
  wizard.server.runs.set('op', { status: 'queued', endedAt: 0 });
  wizard.server.runs.set('op2', { status: 'running', endedAt: 0 });
  wizard.server.operationId = 'op2';
  await wizard.advanceTo(40);
  const view = wizard.view();
  assert.equal(view.spinner, true);
  assert.equal(view.continueButton, false);
  wizard.dispose();
});

test('a waiting pass is force-stopped by its own id', async () => {
  const wizard = await startWizard({ processing: false });
  wizard.server.processing = true;
  wizard.server.operationId = 'saving-a';
  wizard.server.startAnswer = {
    operationId: 'waiting-b',
    status: 'queued'
  };
  await wizard.processAll();
  await wizard.forceStop();
  assert.deepEqual(wizard.server.killed, ['waiting-b'], 'the run in front is left alone');
  wizard.dispose();
});

test('a pass that handed its work to another run follows that run', async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'completed', endedAt: 0, nextOperationId: 'op3' });
  wizard.server.runs.set('op3', { status: 'running', endedAt: 0 });
  await wizard.advanceTo(32);
  const view = wizard.view();
  assert.equal(view.spinner, true, 'the run that took over is still running');
  assert.equal(view.continueButton, false);
  wizard.dispose();
});

test('a promoted run that already ended is shown at the next tick', async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'completed', endedAt: 0, nextOperationId: 'op3' });
  wizard.server.runs.set('op3', { status: 'completed', endedAt: 0 });
  await wizard.advanceTo(32);
  await wizard.advanceTo(38);
  const view = wizard.view();
  assert.equal(view.continueButton, true, 'the run that took over already ended');
  assert.equal(view.spinner, false);
  wizard.dispose();
});

test('after following a hand-off to a run still processing the step reads every 30 seconds again', async () => {
  // The processing status names op3 as the run in front, as the server does while op3 processes.
  const handedOff = { status: 'completed', endedAt: 0, nextOperationId: 'op3' };

  // The hand-off is found on the first read.
  const first = await startWizard({});
  first.server.operationId = 'op3';
  first.server.runs.set('op', handedOff);
  first.server.runs.set('op3', { status: 'running', endedAt: 0 });
  await first.advanceTo(30);
  const firstBaseline = first.server.statusReads;
  await first.advanceTo(90);
  assert.ok(
    first.server.statusReads - firstBaseline <= 3,
    `${first.server.statusReads - firstBaseline} status reads in the 60 seconds after the hand-off`
  );
  first.dispose();

  // The pass reads as waiting in the queue first, then hands off.
  const waiting = await startWizard({});
  waiting.server.operationId = 'op3';
  waiting.server.runs.set('op', { status: 'queued', endedAt: 0 });
  waiting.server.runs.set('op3', { status: 'running', endedAt: 0 });
  await waiting.advanceTo(30);
  waiting.server.runs.set('op', handedOff);
  await waiting.advanceTo(35);
  const waitingBaseline = waiting.server.statusReads;
  await waiting.advanceTo(95);
  assert.ok(
    waiting.server.statusReads - waitingBaseline <= 3,
    `${waiting.server.statusReads - waitingBaseline} status reads in the 60 seconds after the hand-off`
  );
  waiting.dispose();
});

test("another tab's pass that starts after this step's pass completed keeps Continue", async () => {
  const wizard = await startWizard({});
  await wizard.emit('LogProcessingComplete', {
    operationId: 'op',
    success: true,
    canceled: false,
    entriesProcessed: 5,
    linesProcessed: 5
  });
  assert.equal(wizard.view().continueButton, true);
  await wizard.emit('LogProcessingStarted', { operationId: 'other-tab-pass' });
  await wizard.emit('LogProcessingProgress', {
    operationId: 'other-tab-pass',
    percentComplete: 40,
    status: 'processing'
  });
  await wizard.emit('LogProcessingComplete', {
    operationId: 'other-tab-pass',
    success: false,
    canceled: false,
    message: 'Other pass failed'
  });
  const view = wizard.view();
  assert.equal(view.continueButton, true, "the other tab's pass is not this step's pass");
  assert.ok(!view.texts.includes('Other pass failed'));
  wizard.dispose();
});

test('a waiting pass the queue could not start says so', async () => {
  const wizard = await startWizard({});
  wizard.server.processing = false;
  wizard.server.runs.set('op', { status: 'skipped', endedAt: 0 });
  await wizard.advanceTo(40);
  const view = wizard.view();
  assert.ok(view.texts.includes('initialization.logProcessing.failedToProcessDatasource'));
  assert.equal(view.spinner, false);
  assert.equal(view.continueButton, false);
  wizard.dispose();
});

test('a watchdog read refused because the session ended is not repeated', async () => {
  for (const read of ['status', 'run']) {
    for (const status of [401, 403]) {
      const wizard = await startWizard({});
      // The mount's own status read has answered; the watchdog's reads are refused from here on.
      wizard.server.processing = read === 'status';
      wizard.server.refusal = { read, status };
      const before = read === 'status' ? wizard.server.statusReads : 0;
      await wizard.advanceTo(120);
      const sent =
        read === 'status'
          ? wizard.server.statusReads - before
          : wizard.server.asked.filter((id) => id === 'op').length;
      assert.equal(
        sent,
        1,
        `${status} on the ${read} read: no retry can change the answer once the session ended (${sent} reads sent)`
      );
      wizard.dispose();
    }
  }
});
