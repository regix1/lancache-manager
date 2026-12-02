import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, modalTitled } from './component-tree.mjs';
import {
  corruptionManagerOn,
  heldRequest,
  heldTimers,
  logRemovalManagerOn
} from './removal-managers.mjs';

/**
 * A removal dialog that stays open while its request runs keeps showing busy until that request
 * answers. The pending hook's safety timer fires while the request is still out here: the dialog
 * must keep its spinner, keep Cancel and Confirm held, and a second Confirm must send nothing.
 */

/** Confirms the open dialog, fires the pending timer while the request is out, and confirms again. */
const busyAfterTimer = async ({ label, render, titlePart, timers, request }) => {
  const opened = modalTitled(render(), titlePart);
  assert.equal(opened?.props.opened, true, `${label}: the dialog must be open before Confirm`);
  opened.props.onConfirm();
  await turns(2);
  const sent = modalTitled(render(), titlePart);
  assert.equal(sent.props.loading, true, `${label}: the dialog must show busy once Confirm is hit`);

  timers.fireAll();
  await turns(2);
  const later = modalTitled(render(), titlePart);
  later.props.onConfirm();
  await turns(2);
  const broken = [];
  if (later.props.opened !== true || later.props.loading !== true) {
    broken.push(`${label}: the dialog dropped its busy state while its request was still out`);
  }
  if (request.calls !== 1) {
    broken.push(`${label}: a second Confirm sent ${request.calls - 1} more removal request(s)`);
  }
  return broken;
};

const corruptionDialog = async (mode) => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const request = heldRequest();
  const Manager = corruptionManagerOn(hooks, timers, {
    ApiService: {
      getCachedCorruptionDetection: async () => ({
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
      }),
      removeAllCorruptedChunks: request.send,
      removeCorruptedChunks: request.send,
      getFetchOptions: () => ({})
    }
  });
  const render = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  try {
    render();
    await turns(4);
    const tree = render();
    if (mode === 'selected') {
      elementsIn(tree, () => undefined)
        .filter((el) => el.type?.name === 'Checkbox')[1]
        .props.onChange();
      elementsIn(render(), () => undefined)
        .filter((el) => el.type?.name === 'ActionMenuDangerItem')[0]
        .props.onClick();
      return await busyAfterTimer({
        label: 'CorruptionManager remove selected',
        render,
        titlePart: 'removeSelected',
        timers,
        request
      });
    }
    elementsIn(tree)
      .filter((el) => el.type?.name === 'Button' && el.props.color === 'destructive')[0]
      .props.onClick();
    return await busyAfterTimer({
      label: 'CorruptionManager service removal',
      render,
      titlePart: 'repeatedMissTitle',
      timers,
      request
    });
  } finally {
    unmount();
  }
};

const logRemovalDialog = async () => {
  const { hooks, draw, unmount } = hookStore();
  const timers = heldTimers();
  const request = heldRequest();
  const Manager = logRemovalManagerOn(hooks, timers, {
    ApiService: {
      getServiceLogCountsByDatasource: async () => [
        { datasource: 'alpha', enabled: true, logsWritable: true, serviceCounts: { steam: 12 } }
      ],
      removeServiceFromDatasourceLogs: request.send
    }
  });
  const render = () =>
    draw(() => Manager({ authMode: 'authenticated', mockMode: false, onError: () => undefined }));
  try {
    render();
    await turns(4);
    elementsIn(render())
      .find((el) => el.type?.name === 'ServiceRow')
      .props.onClick();
    return await busyAfterTimer({
      label: 'LogRemovalManager service log removal',
      render,
      titlePart: 'removeServiceLogs',
      timers,
      request
    });
  } finally {
    unmount();
  }
};

test('removal dialogs kept open during their request stay busy until it answers, past the pending timer', async () => {
  const dialogs = [
    () => corruptionDialog('service'),
    () => corruptionDialog('selected'),
    logRemovalDialog
  ];
  assert.ok(dialogs.length > 0, 'at least one removal dialog must be checked');
  const broken = [];
  for (const dialog of dialogs) broken.push(...(await dialog()));
  assert.deepEqual(broken, [], broken.join('\n'));
});
