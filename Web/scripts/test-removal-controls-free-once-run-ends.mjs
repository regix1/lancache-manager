import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, modalTitled } from './component-tree.mjs';
import {
  corruptionManagerOn,
  heldRequest,
  heldTimers,
  logRemovalManagerOn
} from './removal-managers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A removal started from the Log Removal or Corruption card, whose `running` row reaches the page
 * before or after its own POST answer, and whose run then ends. Once the run has ended and its POST
 * has answered, every control the card offered before the press is offered again at once: none
 * stays disabled with "A removal is running" until the pending hook's safety timer fires. The
 * safety timer is held for the whole test, so it never frees anything here.
 */

const CONTROLS = new Set([
  'Button',
  'Checkbox',
  'ActionMenuItem',
  'ActionMenuDangerItem',
  'EnhancedDropdown'
]);

/** The server's run list as the notifications context hands it to the card. */
const runList = () => {
  const box = { runs: [] };
  box.bindings = {
    useNotifications: () => ({
      runs: box.runs,
      isAnyRemovalRunning: box.runs.some((run) => run.status === 'running'),
      addNotification: () => undefined
    }),
    useOperationBusy: ({ types, status }) =>
      box.runs.some((run) => types.includes(run.type) && status.includes(run.status))
  };
  return box;
};

/** Every control in the drawn card, with whether it is offered. */
const controlsIn = (tree) =>
  elementsIn(tree, () => undefined)
    .filter((el) => CONTROLS.has(el.type?.name))
    .map((el, index) => ({
      at: `${el.type.name} #${index}`,
      disabled: el.props.disabled === true
    }));

const cachedScan = {
  hasCachedResults: true,
  contractVersion: 4,
  scanId: '11111111-2222-4333-8444-555555555555',
  detectionMethod: 'repeated_miss',
  settings: { threshold: 3, lookbackDays: 30 },
  detectionCounts: { repeated_miss: 6 },
  corruptionCounts: { steam: 4, epic: 2 },
  totalServicesWithCorruption: 2,
  totalCorruptedChunks: 6,
  lastDetectionTime: '2026-11-28T00:00:00Z'
};

/** The Log Removal card, its Clear on the `steam` row pressed and confirmed. */
const logRemoval = {
  label: 'Log Removal service Clear',
  run: { type: 'log_removal', details: { service: 'steam' } },
  answer: { status: 'running', operationId: 'log-run' },
  mount: (hooks, timers, runs, request) =>
    logRemovalManagerOn(hooks, timers, {
      ...runs.bindings,
      ApiService: {
        getServiceLogCountsByDatasource: async () => [
          { datasource: 'alpha', enabled: true, logsWritable: true, serviceCounts: { steam: 12 } }
        ],
        removeServiceFromDatasourceLogs: request.send
      }
    }),
  props: { authMode: 'authenticated', mockMode: false, onError: () => undefined },
  press: async (render) => {
    elementsIn(render())
      .find((el) => el.type?.name === 'ServiceRow')
      .props.onClick();
    modalTitled(render(), 'removeServiceLogs').props.onConfirm();
  }
};

const corruptionManager = (hooks, timers, runs, request) =>
  corruptionManagerOn(hooks, timers, {
    ...runs.bindings,
    ApiService: {
      getCachedCorruptionDetection: async () => cachedScan,
      removeCorruptedChunks: request.send,
      removeAllCorruptedChunks: request.send,
      getFetchOptions: () => ({})
    }
  });

/** The Corruption card, the Remove on its first service row pressed and confirmed. */
const corruptionService = {
  label: 'Corruption service Remove',
  run: { type: 'corruption_removal', details: { service: 'steam' } },
  answer: { message: 'started', service: 'steam' },
  mount: corruptionManager,
  props: { authMode: 'authenticated', mockMode: false },
  press: async (render) => {
    elementsIn(render())
      .filter((el) => el.type?.name === 'Button' && el.props.color === 'destructive')[0]
      .props.onClick();
    modalTitled(render(), 'repeatedMissTitle').props.onConfirm();
  }
};

/** The Corruption card, one service selected and Remove selected confirmed. */
const corruptionSelected = {
  label: 'Corruption Remove selected',
  run: { type: 'corruption_removal', details: { operationId: 'selected-run' } },
  answer: { started: true, operationId: 'selected-run' },
  mount: corruptionManager,
  props: { authMode: 'authenticated', mockMode: false },
  press: async (render) => {
    elementsIn(render(), () => undefined)
      .filter((el) => el.type?.name === 'Checkbox')[1]
      .props.onChange();
    elementsIn(render(), () => undefined)
      .filter((el) => el.type?.name === 'ActionMenuDangerItem')[0]
      .props.onClick();
    modalTitled(render(), 'removeSelected').props.onConfirm();
  }
};

/** The three steps of one removal; the run can end only after it was listed as running. */
const ORDERS = ordersOf(['listed', 'answered', 'ended']).filter(
  (order) => order.indexOf('listed') < order.indexOf('ended')
);

const runOrder = async (card, order) => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const runs = runList();
  const request = heldRequest();
  const Manager = card.mount(hooks, timers, runs, request);
  const render = () => draw(() => Manager(card.props));
  try {
    render();
    await turns(4);
    const before = controlsIn(render());
    await card.press(render);
    await turns(2);
    const steps = {
      listed: () => {
        runs.runs = [{ id: 'run-1', ...card.run, status: 'running' }];
      },
      answered: () => request.answer.resolve(card.answer),
      ended: () => {
        runs.runs = [{ id: 'run-1', ...card.run, status: 'completed' }];
      }
    };
    for (const step of order) {
      steps[step]();
      await turns(2);
      render();
      await turns(2);
    }
    const after = controlsIn(render());
    const stillHeld = before
      .filter((control, index) => !control.disabled && after[index]?.disabled)
      .map((control) => control.at);
    return stillHeld.length > 0
      ? [
          `${card.label}, steps ${order.join(' then ')}: after the run ended and its POST answered, ${stillHeld.join(', ')} stay disabled until the safety timer`
        ]
      : [];
  } finally {
    unmount();
  }
};

test('removal controls are offered again once the run has ended, whichever came first: the running row or the POST answer', async () => {
  const cards = [logRemoval, corruptionService, corruptionSelected];
  assert.ok(ORDERS.length > 0, 'at least one order of the steps is run');
  const broken = [];
  for (const card of cards) {
    for (const order of ORDERS) broken.push(...(await quietConsole(() => runOrder(card, order))));
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
