import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, turns } from './component-hooks.mjs';
import { buttonLabeled, ofType, textsIn } from './component-tree.mjs';
import { datasource } from './log-processing-step.mjs';
import { compileToUrl } from './transpile-module.mjs';

/**
 * The setup wizard's log step on an install with two datasources. An import that ended is followed by
 * another one: the same import again after a cancel or a failure, or the next datasource. The new
 * import never shows how the last one ended, and the first finished import leaves the second
 * datasource reachable.
 */

const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);

const TEXT = 'initialization.logProcessing';
const SOURCES = [datasource(), datasource({ name: 'beta' })];
const PROCESS_ALL = `${TEXT}.processAllLogs`;

/**
 * The step with its start requests held, on a server that answers `status`; `press` clicks the
 * import button of a start.
 */
const openStep = async (status = { isProcessing: false, status: 'idle' }) => {
  const hub = eventHub();
  const translation = { t: (key) => key };
  let page;
  const request =
    (name) =>
    (...args) =>
      page.held(name)(...args);
  const { draw, unmount } = mount(
    'src/components/initialization/steps/LogProcessingStep.tsx',
    'LogProcessingStep',
    {
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      useTranslation: () => translation,
      useSignalR: () => hub,
      useConfig: () => ({ config: { dataSources: SOURCES } }),
      useSelectionSet: () => ({ selected: new Set(), toggle: () => undefined }),
      translateRecoveryStage: (key) => key,
      formatCount: String,
      getErrorMessage: String,
      getChangeErrorMessage: String,
      // The watchdog waits 30 seconds for an event, which no case here does.
      setInterval: () => 0,
      clearInterval: () => undefined,
      ApiService: {
        getProcessingStatus: async () => status,
        getLogPositions: async () => [],
        resetLogPosition: request('reset'),
        resetDatasourceLogPosition: request('reset'),
        processAllLogs: request('start'),
        processDatasourceLogs: request('start')
      }
    }
  );
  const props = { onComplete: () => undefined, onSkip: () => undefined };
  page = heldPage(() => draw(props), unmount);
  await page.settle();

  const sourceButtons = () =>
    ofType(page.drawOnce(), 'Button').filter((button) =>
      [button.props.children].flat().includes(`${TEXT}.processThisDatasource`)
    );
  /** The import button of `start`: every log, or the datasource of that name. */
  const importButton = (start) =>
    start === 'all'
      ? buttonLabeled(page.drawOnce(), PROCESS_ALL)
      : sourceButtons()[SOURCES.findIndex(({ name }) => name === start)];
  const press = async (start) => {
    importButton(start).props.onClick({ stopPropagation: () => undefined });
    await page.settle();
  };
  /** Answers the one held request called `name`. */
  const answer = async (name, body) => {
    const sent = page.reads.filter(({ api }) => api === name);
    assert.equal(sent.length, 1, `the import sends one ${name} request`);
    await page.answer(sent, body);
  };
  const deliver = async (event, body) => {
    hub.deliver(event, body);
    await turns(2);
    await page.settle();
  };
  /** Runs an import from its click to its completion event. */
  const runImport = async (start, operationId, ending) => {
    await press(start);
    await answer('reset');
    await answer('start', { operationId });
    await deliver('LogProcessingProgress', {
      operationId,
      status: 'processing',
      percentComplete: 40
    });
    await deliver('LogProcessingComplete', { operationId, ...ending });
  };
  /** The percent and the status of the progress box, or null when the step draws no box. */
  const box = () => {
    const tree = page.drawOnce();
    const [bar] = ofType(tree, 'ProgressBar');
    if (!bar) return null;
    const texts = textsIn(tree);
    return `${texts[texts.indexOf(`${TEXT}.status`) + 1]} at ${bar.props.value} %`;
  };
  return { ...page, importButton, press, answer, deliver, runImport, box };
};

const CANCELED = { success: false, canceled: true, message: 'signalr.logProcessing.canceled' };
const FAILED = { success: false, canceled: false, message: 'signalr.logProcessing.failed' };
const COMPLETED = { success: true, canceled: false, entriesProcessed: 5, linesProcessed: 9 };

test('an import started again waits for its own progress, not the ending of the last one', async () => {
  const stale = [];
  for (const start of ['all', 'alpha']) {
    for (const [ended, ending] of Object.entries({ canceled: CANCELED, failed: FAILED })) {
      // The first progress event can come before or after the answer that names the new import.
      for (const steps of [
        ['start answers', 'progress'],
        ['progress', 'start answers']
      ]) {
        const step = await openStep();
        await step.runImport(start, 'first', ending);
        const look = (moment) => {
          const shown = step.box();
          if (shown !== null) stale.push(`${start} after a ${ended} import, ${moment}: ${shown}`);
        };

        await step.press(start);
        look('at the click');
        await step.answer('reset');
        look('once the log position is reset');
        for (const next of steps) {
          if (next === 'progress') {
            await step.deliver('LogProcessingProgress', {
              operationId: 'second',
              status: 'processing',
              percentComplete: 12
            });
            assert.equal(
              step.box(),
              'status.words.running at 12 %',
              'the new import shows its progress'
            );
          } else {
            await step.answer('start', { operationId: 'second' });
            if (steps[0] === next) look('once the start is answered');
          }
        }
        assert.equal(
          step.box(),
          'status.words.running at 12 %',
          'the new import keeps its progress'
        );
        step.unmount();
      }
    }
  }
  assert.deepEqual(stale, [], `the new import shows how the last one ended: ${stale.join('; ')}`);
});

test('after a reload the bar of a running import starts at the percent of the server', async () => {
  const running = { isProcessing: true, operationId: 'first', status: 'processing' };
  // The server leaves the percent out until the import has reported its first progress.
  for (const [answer, percent] of [
    [{ ...running, percentComplete: 63.5 }, 63.5],
    [running, 0]
  ]) {
    const step = await openStep(answer);
    assert.equal(step.box(), `status.words.running at ${percent} %`);
    step.unmount();
  }
});

test('with two datasources every import button stays after an import completed', async () => {
  const step = await openStep();
  const wrong = [];
  const look = (moment) => {
    for (const start of ['all', ...SOURCES.map(({ name }) => name)]) {
      const button = step.importButton(start);
      if (!button) wrong.push(`${moment}: no import button for ${start}`);
      else if (button.props.disabled || button.props['aria-disabled'])
        wrong.push(`${moment}: the import button for ${start} is off`);
    }
    const texts = textsIn(step.drawOnce());
    if (!texts.includes(`${TEXT}.subtitleMultiple`))
      wrong.push(`${moment}: the line under the title does not name the number of datasources`);
    if (texts.includes(`${TEXT}.subtitleComplete`))
      wrong.push(`${moment}: the line under the title says every log was processed`);
    if (!buttonLabeled(step.drawOnce(), `${TEXT}.continue`))
      wrong.push(`${moment}: no Continue button`);
  };

  await step.runImport('alpha', 'first', COMPLETED);
  look('after alpha');
  assert.deepEqual(wrong, [], `the second datasource is out of reach: ${wrong.join('; ')}`);

  await step.press('beta');
  assert.deepEqual(
    step.reads.map(({ api, args }) => [api, args[0]]),
    [['reset', 'beta']],
    'the button of beta starts the import of beta'
  );
  assert.equal(step.box(), null, 'the import of beta shows the progress of alpha');
  await step.answer('reset');
  await step.answer('start', { operationId: 'second' });
  await step.deliver('LogProcessingComplete', { operationId: 'second', ...COMPLETED });
  look('after beta');
  assert.deepEqual(wrong, [], `no datasource can be imported again: ${wrong.join('; ')}`);
  step.unmount();
});
