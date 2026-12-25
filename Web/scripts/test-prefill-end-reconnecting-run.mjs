import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';
import { mountPage, sessionNamed } from './prefill-page.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  findSoleNode,
  make,
  parseSource
} from './transpile-module.mjs';

const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const { shownGameName } = await import(await compileToUrl('../src/utils/shownGameName.ts'));

// A prefill run stuck reconnecting offers End in the place of its Cancel, on the Prefill page card and
// in the schedule activity window. End looks like the Cancel it replaces, stays usable after a recorded
// cancel, shows busy in place, and one click sends one end.

const {
  getPrefillProgressStateKey,
  getPrefillRunProgress,
  getPrefillRunReasonKey,
  isPrefillRunActive,
  prefillRunKey
} = await import(await compileTree('../src/components/features/prefill/hooks/prefillTypes.ts'));

const spinner = () => React.createElement('span', { className: 'test-spinner' });
const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner: spinner,
  useOptionalDirectoryPermissionsContext: () => null
});
const content = ({ children }) => React.createElement(React.Fragment, null, children);
const t = (key, values) => (values?.name ? `${key}:${values.name}` : key);

/**
 * Every run action `<button>` in the markup (its label names the run), with its class set, its
 * attributes and its inner markup. The card's own details toggle is left out.
 */
const buttonsOf = (html) =>
  [...html.matchAll(/<button([^>]*aria-label="prefill\.runs\.[^"]*"[^>]*)>(.*?)<\/button>/g)].map(
    ([, attributes, inner]) => ({
      classes: new Set(
        attributes
          .match(/class="([^"]*)"/)[1]
          .split(/\s+/)
          .filter(Boolean)
      ),
      variant: attributes.match(/data-variant="([^"]*)"/)?.[1],
      disabled: /\sdisabled=""/.test(attributes),
      label: attributes.match(/aria-label="([^"]*)"/)?.[1],
      inner
    })
  );

const runOf = (overrides = {}) => ({
  runId: 'run-1',
  sessionId: 'session',
  daemonInstanceId: 'daemon',
  scheduleName: 'Daily',
  options: { selection: 'selected', appIds: ['440'], operatingSystems: ['windows'] },
  snapshot: {
    startedAt: '2026-09-13T23:42:13Z',
    state: 'downloading',
    totalApps: 1,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    skippedApps: 0,
    canceledApps: 0,
    bytesTransferred: 10
  },
  recovering: false,
  cancelRequested: false,
  ...overrides
});

// (i) The Prefill page card, lifted from its source with the shipped Button.
const cardSource = parseSource(
  'src/components/features/prefill/PrefillProgressCard.tsx',
  ts.ScriptKind.TSX
);
const PrefillProgressCard = bindLifted(
  findSoleNode(
    cardSource,
    'run card',
    (node) => ts.isFunctionDeclaration(node) && node.name?.text === 'PrefillProgressCard'
  )
    .getText(cardSource)
    .replace(/^export\s+/, ''),
  {
    React,
    useTranslation: () => ({ t }),
    useContext: React.useContext,
    useEffect: React.useEffect,
    useId: React.useId,
    useState: React.useState,
    PrefillContext: React.createContext(null),
    FormattedTimestamp: () => null,
    Card: content,
    Button,
    Tooltip: content,
    Alert: content,
    CollapsibleRegion: content,
    ProgressBar: () => null,
    Badge: content,
    VARIANT_BY_STATUS,
    ChevronDown: () => null,
    Download: () => null,
    LoadingSpinner: spinner,
    isPrefillRunActive,
    getPrefillProgressStateKey,
    getPrefillRunReasonKey,
    shownGameName,
    formatBytes: String,
    formatSpeed: String,
    formatPercent: String,
    formatCount: String,
    formatTimeRemaining: String,
    formatEtaShort: String
  },
  { jsx: ts.JsxEmit.React }
);
const renderCard = (run, props = {}) =>
  buttonsOf(
    renderToStaticMarkup(
      React.createElement(PrefillProgressCard, {
        run,
        serviceId: 'steam',
        progress: getPrefillRunProgress(run),
        onCancel: () => undefined,
        onEnd: () => undefined,
        ...props
      })
    )
  );

test('the card shows End in place of Cancel only for a reconnecting run, styled like Cancel', () => {
  const cancelButtons = renderCard(runOf());
  assert.equal(cancelButtons.length, 1, 'a running card shows one action');
  assert.match(cancelButtons[0].inner, /common\.cancel/);
  assert.doesNotMatch(cancelButtons[0].inner, /prefill\.runs\.end/);

  const endButtons = renderCard(runOf({ recovering: true }));
  assert.equal(endButtons.length, 1, 'a reconnecting card shows exactly one action');
  const [end] = endButtons;
  assert.match(end.inner, /prefill\.runs\.end/);
  assert.doesNotMatch(end.inner, /common\.cancel/);
  assert.equal(end.label, 'prefill.runs.endRun:Daily');
  assert.equal(end.disabled, false);
  assert.equal(end.variant, 'default');
  assert.equal(end.variant, cancelButtons[0].variant);
  assert.deepEqual([...end.classes].sort(), [...cancelButtons[0].classes].sort());

  const afterCancel = renderCard(runOf({ recovering: true, cancelRequested: true }), {
    isCanceling: true
  });
  assert.equal(afterCancel.length, 1);
  assert.match(afterCancel[0].inner, /prefill\.runs\.end/);
  assert.equal(afterCancel[0].disabled, false, 'End stays usable after a recorded cancel');

  const ending = renderCard(runOf({ recovering: true }), { isEnding: true });
  assert.equal(ending.length, 1, 'the busy End is the same single button');
  assert.match(ending[0].inner, /btn-busy-content/);
  assert.match(ending[0].inner, /prefill\.runs\.end/);
  assert.match(ending[0].inner, /test-spinner/);
});

// (ii) The Prefill page hook on a hook store against a stand-in hub.
const SESSION_ID = 'session';
const hubRun = () => ({
  ...runOf({ sessionId: SESSION_ID, historyIncomplete: false }),
  snapshot: {
    ...runOf().snapshot,
    operationId: 'run-1',
    daemonInstanceId: 'daemon',
    sequence: 1,
    updatedAt: '2026-09-13T23:43:13Z',
    selectionResolved: true
  }
});
const hubSession = () => ({
  ...sessionNamed(SESSION_ID, 'Active'),
  userId: 'admin',
  createdAt: '2026-09-13T23:00:00Z',
  authState: 'Authenticated',
  loginAttempt: 1,
  daemonInstanceId: 'daemon',
  features: [
    'concurrentPrefill',
    'operationProgress',
    'targetedCancel',
    'inlineSelection',
    'activeOperations'
  ],
  maxConcurrentRuns: 3,
  runs: [hubRun()]
});
const standInHub = () => {
  const runReads = [];
  const ends = [];
  return {
    state: 'Connected',
    runReads,
    ends,
    on: () => undefined,
    onreconnecting: () => undefined,
    onreconnected: () => undefined,
    onclose: () => undefined,
    start: async () => undefined,
    stop: async () => undefined,
    invoke: (method) => {
      if (method === 'GetMySessions') return Promise.resolve([hubSession()]);
      return Promise.resolve(undefined);
    },
    read: () => new Promise((resolve, reject) => runReads.push({ resolve, reject })),
    end: (...values) => new Promise((resolve, reject) => ends.push({ values, resolve, reject }))
  };
};
/** The hook adopting a running session whose first run-list read failed, so its run is reconnecting. */
const reconnectingPage = async (t) => {
  const hub = standInHub();
  t.mock.method(globalThis, 'fetch', hub.read);
  const page = await mountPage({ build: () => hub, endRun: hub.end });
  assert.equal(hub.runReads.length, 1, 'the page never read the run list');
  hub.runReads[0].reject(new Error('The run list read timed out.'));
  await page.settle();
  assert.equal(
    page.shown.runs.find((run) => run.runId === 'run-1')?.recovering,
    true,
    'the failed read did not mark the run reconnecting'
  );
  return { hub, page };
};

test('two End clicks in one tick send one end, and the run shows busy until it answers', async (context) => {
  const { hub, page } = await reconnectingPage(context);
  const first = page.shown.endReconnectingRun('run-1');
  const second = page.shown.endReconnectingRun('run-1');
  await page.settle();
  assert.equal(hub.ends.length, 1, 'a repeat click sent a second end');
  assert.deepEqual(hub.ends[0].values.slice(0, 2), [SESSION_ID, 'run-1']);
  assert.deepEqual(page.shown.endingRunIds, ['run-1']);

  hub.ends[0].resolve(undefined);
  await page.settle();
  assert.deepEqual(page.shown.endingRunIds, ['run-1'], 'busy cleared before the run list was read');
  hub.runReads.at(-1).resolve([]);
  await Promise.all([first, second]);
  await page.settle();
  assert.deepEqual(page.shown.endingRunIds, []);
});

test('a refused End shows its own error and leaves the run list alone', async (context) => {
  const { hub, page } = await reconnectingPage(context);
  const runsBefore = page.shown.runs;
  const ending = page.shown.endReconnectingRun('run-1');
  await page.settle();
  hub.ends[0].reject(new Error('The run is still reconnecting.'));
  await ending;
  await page.settle();
  assert.equal(page.shown.runErrors['run-1'], 'prefill.log.failedEndRun');
  assert.deepEqual(page.shown.runs, runsBefore);
  assert.deepEqual(page.shown.endingRunIds, []);
});

test('a session change empties the ending runs', async (context) => {
  const { page } = await reconnectingPage(context);
  void page.shown.endReconnectingRun('run-1');
  await page.settle();
  assert.deepEqual(page.shown.endingRunIds, ['run-1']);
  page.shown.setSession(null);
  await page.settle();
  assert.deepEqual(page.shown.endingRunIds, []);
});

test('unmounting the page drops sessionRef so a late answer cannot end the next session', async (context) => {
  const { page } = await reconnectingPage(context);
  assert.equal(page.shown.sessionRef.current?.id, SESSION_ID);
  page.unmount();
  assert.equal(page.shown.sessionRef.current, null);
});

// (iii) The schedule activity window's running row, lifted from the modal's run list the way the card
// is lifted: the modal itself needs a page around it.
const modalSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx',
  ts.ScriptKind.TSX
);
const shownRuns = [];
const shownContainers = {};
const runningRow = bindLifted(
  findSoleNode(
    modalSource,
    'running run row',
    (node) =>
      ts.isArrowFunction(node) &&
      ts.isCallExpression(node.parent) &&
      node.parent.expression.getText(modalSource) === 'activeRuns.map'
  ).getText(modalSource),
  {
    React,
    t,
    baseKey: 'config',
    clock: {},
    disabled: false,
    activeRuns: shownRuns,
    containers: shownContainers,
    SCHEDULED_PREFILL_PLATFORM_UI: { steam: { icon: () => null, rowClassName: 'steam-row' } },
    getPrefillRunProgress,
    getPrefillProgressStateKey,
    prefillRunKey,
    shownGameName,
    formatBytes: String,
    formatSpeed: String,
    formatEtaShort: String,
    formatTimestamp: String,
    LoadingSpinner: spinner,
    ProgressBar: () => null,
    Alert: content,
    Button
  },
  { jsx: ts.JsxEmit.React }
);
const renderRow = (run, containerOverrides = {}) => {
  const entry = { run, serviceKey: 'steam' };
  shownRuns.splice(0, shownRuns.length, entry);
  Object.assign(shownContainers, {
    containersByServiceKey: new Map(),
    cancelingRunIds: [],
    endingRunIds: [],
    runErrors: {},
    handleCancelPersistentDownload: async () => undefined,
    handleEndReconnectingRun: async () => undefined,
    ...containerOverrides
  });
  return buttonsOf(renderToStaticMarkup(runningRow(entry)));
};

test('the schedule window shows End in place of Cancel for a reconnecting run, styled like Cancel', () => {
  const [cancel, ...otherCancel] = renderRow(runOf());
  assert.equal(otherCancel.length, 0);
  assert.match(cancel.inner, /common\.cancel/);

  const endButtons = renderRow(runOf({ recovering: true }));
  assert.equal(endButtons.length, 1, 'a reconnecting row shows exactly one action');
  const [end] = endButtons;
  assert.match(end.inner, /prefill\.runs\.end/);
  assert.equal(end.label, 'prefill.runs.endRun:Daily');
  assert.ok(end.classes.has('scheduled-prefill-activity-runs__cancel'));
  assert.ok(end.classes.has('action-stop'), 'End lost the filled stop look');
  assert.equal(end.variant, 'filled');
  assert.deepEqual([...end.classes].sort(), [...cancel.classes].sort());

  const [afterCancel] = renderRow(runOf({ recovering: true, cancelRequested: true }));
  assert.match(afterCancel.inner, /prefill\.runs\.end/);
  assert.equal(afterCancel.disabled, false, 'End stays usable after a recorded cancel');

  const ending = renderRow(runOf({ recovering: true }), { endingRunIds: ['run-1'] });
  assert.equal(ending.length, 1, 'the busy End is the same single button');
  assert.match(ending[0].inner, /btn-busy-content/);
  assert.match(ending[0].inner, /prefill\.runs\.end/);
});
