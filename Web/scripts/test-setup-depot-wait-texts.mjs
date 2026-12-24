import assert from 'node:assert/strict';
import test from 'node:test';
import { advanceSeconds, eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType } from './component-tree.mjs';
import { ApiError, failedAttempt } from './failure-attempt.mjs';
import { compileToUrl } from './transpile-module.mjs';

/**
 * The setup depot step while another run holds the depot lock. A refused Generate leaves no
 * "operation in progress" box behind and offers no Retry that downloads from GitHub instead, and an
 * import that was started elsewhere keeps its success text until the step moves on, also when the
 * connection comes back in between.
 */

const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);

const TEXT = 'initialization.depotInit';
const SCANNING = { steamKit2: { isRebuildRunning: true }, database: { totalMappings: 42 } };
const IDLE = { steamKit2: { isRebuildRunning: false }, database: { totalMappings: 42 } };

/** The depot step's choices, with the first status read and the Generate request held. */
const openChoices = async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  const hub = eventHub();
  const translation = { t: (key) => key };
  const server = { reads: 0, completed: 0 };
  let page;
  const { draw, unmount } = mount(
    'src/components/initialization/steps/DepotInitStep.tsx',
    'DepotInitStep',
    {
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      ApiError,
      failedAttempt,
      useTranslation: () => translation,
      useSignalR: () => hub,
      getErrorMessage: String,
      getChangeErrorMessage: (error) => error.message,
      ApiService: {
        getPicsStatus: async () => {
          server.reads += 1;
          return server.reads === 1 ? page.held('status')() : IDLE;
        },
        triggerSteamKitRebuild: () => page.held('generate')(),
        downloadPrecreatedDepotData: () => page.held('download')()
      }
    }
  );
  const nothing = () => undefined;
  const props = {
    picsData: null,
    onGenerateOwn: nothing,
    onContinue: nothing,
    onComplete: () => {
      server.completed += 1;
    }
  };
  page = heldPage(() => draw(props), unmount);
  await page.settle();
  const heldRead = (name) => page.reads.filter(({ api }) => api === name);
  const shows = (text) =>
    elementsIn(page.drawOnce()).some(({ props: given }) => [given.children].flat().includes(text));
  const close = () => {
    unmount();
    t.mock.timers.reset();
  };
  return { ...page, hub, server, heldRead, shows, close };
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
    await step.answer(step.heldRead('status'), SCANNING);
    assert.equal(ofType(step.drawOnce(), 'LoadingSpinner').length, 1, 'the box shows the wait');

    refuse(step.heldRead('generate')[0]);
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
    await step.answer(step.heldRead('status'), IDLE);
    buttonLabeled(step.drawOnce(), `${TEXT}.generate`).props.onClick();
    await step.settle();
    refuse(step.heldRead('generate')[0]);
    await step.settle();
    assert.equal(ofType(step.drawOnce(), 'Alert').length, 1, 'the refusal is shown');

    buttonLabeled(step.drawOnce(), 'common.retry')?.props.onClick();
    await step.settle();
    if (step.heldRead('download').length > 0) downloaded.push(name);
    step.close();
  }
  assert.deepEqual(downloaded, [], `Retry downloads from GitHub after: ${downloaded.join('; ')}`);
});

test('an import started elsewhere keeps its success text through a reconnect', async (t) => {
  const step = await openChoices(t);
  await step.answer(step.heldRead('status'), SCANNING);
  step.hub.deliver('DepotMappingComplete', {
    scanMode: 'github',
    success: true,
    stageKey: 'signalr.depotMapping.github.complete',
    context: {}
  });
  await step.settle();
  await reconnectHub(step.hub, step);

  assert.equal(step.server.reads, 2, 'the reconnect reads the status again');
  assert.ok(step.shows(`${TEXT}.mappingsImportedSuccess`), 'the success text was cleared');
  await advanceSeconds(
    t,
    2,
    () => undefined,
    () => step.settle()
  );
  assert.equal(step.server.completed, 1, 'the step moves on once');
  step.close();
});
