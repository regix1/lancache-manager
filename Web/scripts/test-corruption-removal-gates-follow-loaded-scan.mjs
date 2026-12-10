import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { elementsIn, modalTitled } from './component-tree.mjs';
import { corruptionManagerOn, heldTimers, cachedCorruptionScan } from './removal-managers.mjs';
import { operationBusyFor, ordersOf } from './transpile-module.mjs';

/**
 * Management > Corruption with a repeated-miss scan loaded and its services selected. The removal
 * controls act on that loaded scan, so the folder checks that disable them follow the loaded scan's
 * method, not the method of a scan another client runs. And while any corruption scan runs, waits
 * or is being stopped, the rows are hidden or about to change, so Remove all, Remove selected and an
 * open Remove all confirm are disabled, as every other control on the card already is.
 *
 * The shipped card is drawn whole over a run list and folder state the test changes between draws,
 * with the shipped `useOperationBusy`.
 */

const REMOVE_ALL = 'management.corruption.removeAllSuspects';
const REMOVE_SELECTED = 'management.corruption.removeSelectedSuspects';
const SELECT_ALL = 'management.batchSelect.selectAll';
const REMOVE_ALL_DIALOG = 'removeAllRepeatedMissTitle';
const DESELECT_ALL = 'management.batchSelect.deselectAll';

const healthyFolders = {
  logsReadOnly: false,
  cacheReadOnly: false,
  logsDiskFull: false,
  cacheDiskFull: false,
  logsExist: true,
  cacheExist: true,
  checkingPermissions: false
};
const openReopenGate = { available: true, messageKey: null };

/** The Corruption card over `page.runs`, `page.folders` and `page.reopenGate`, read on every draw. */
const mountCard = async (page) => {
  const { hooks, draw, unmount } = hookStore();
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    useNotifications: () => ({
      runs: page.runs,
      isAnyRemovalRunning: false,
      addNotification: () => undefined
    }),
    useOperationBusy: (options) => operationBusyFor(options, page.runs),
    useDirectoryPermissionsContext: () => page.folders,
    getNginxReopenGate: () => page.reopenGate,
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    API_BASE: '/api',
    ApiService: {
      getCachedCorruptionDetection: async () => cachedCorruptionScan,
      getFetchOptions: (options) => options ?? {}
    }
  });
  const render = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  const settle = async () => {
    render();
    for (let step = 0; step < 6; step += 1) {
      await turns(1);
      render();
    }
  };
  await settle();
  const elements = () => elementsIn(render(), () => undefined);
  const menuItem = (label) =>
    elements().find(
      (element) => element.type?.name === 'ActionMenuDangerItem' && element.props.children === label
    );
  return { render, settle, elements, menuItem, unmount };
};

/** Selects every flagged service through the card's Select all box. */
const selectAll = async (card) => {
  const box = card
    .elements()
    .find((element) => element.type?.name === 'Checkbox' && element.props.label === SELECT_ALL);
  assert.ok(box, 'the loaded scan drew no Select all box');
  assert.equal(box.props.disabled, false, 'Select all was disabled on a healthy card');
  box.props.onChange();
  await card.settle();
  assert.equal(
    card.menuItem(REMOVE_SELECTED)?.props.disabled,
    false,
    'Remove selected was not offered after every service was selected on a healthy card'
  );
};

/** Clicks Remove all when the card offers it, as a person would; a disabled item takes no click. */
const openRemoveAll = async (card) => {
  const item = card.menuItem(REMOVE_ALL);
  assert.ok(item, 'the card drew no Remove all item');
  if (item.props.disabled !== true) item.props.onClick();
  await card.settle();
};

/** The removal controls the card offers: each one named, with whether a click would act. */
const offeredRemovals = (card) => {
  const dialog = modalTitled(card.render(), REMOVE_ALL_DIALOG);
  const offered = [];
  if (card.menuItem(REMOVE_ALL)?.props.disabled !== true) offered.push('Remove all');
  if (card.menuItem(REMOVE_SELECTED)?.props.disabled !== true) offered.push('Remove selected');
  if (dialog?.props.opened === true && dialog.props.confirmDisabled !== true)
    offered.push('the open Remove all confirm');
  return offered;
};

/**
 * Whether the controls a corruption scan leaves enabled still carry the loaded scan's need: the
 * selection box goes disabled for a logs need, and the nginx reopen gates around the removal items
 * close for the nginx need.
 */
const loadedNeedShown = (card, shownBy) => {
  const elements = card.elements();
  if (shownBy === 'selection') {
    const box = elements.find(
      (element) =>
        element.type?.name === 'Checkbox' &&
        (element.props.label === SELECT_ALL || element.props.label === DESELECT_ALL)
    );
    return box?.props.disabled === true;
  }
  const gates = elements.filter((element) => element.type?.name === 'NginxReopenActionGate');
  return gates.length > 0 && gates.every((gate) => gate.props.available === false);
};

const detectionRun = (status, detectionMethod) => ({
  id: 'other-client-scan',
  type: 'corruption_detection',
  status,
  details: {
    operationId: 'other-client-scan',
    detectionMethod,
    ...(detectionMethod === 'structural' ? { scanMode: 'full' } : {})
  }
});

// Each check a repeated-miss removal needs that a structural one does not, paired with the control
// a corruption scan leaves enabled that shows it: the logs folder must exist, be writable and have
// room, and nginx must be able to reopen the logs after the rewrite.
const repeatedMissNeeds = [
  ['a full logs disk', { folders: { ...healthyFolders, logsDiskFull: true } }, 'selection'],
  ['a read-only logs folder', { folders: { ...healthyFolders, logsReadOnly: true } }, 'selection'],
  ['a missing logs folder', { folders: { ...healthyFolders, logsExist: false } }, 'selection'],
  [
    'a closed nginx reopen gate',
    { reopenGate: { available: false, messageKey: 'management.nginxReopen.enablePidHost' } },
    'nginx gate'
  ]
];

test('the repeated-miss removal checks follow the loaded scan while another client runs a structural scan', async () => {
  assert.ok(repeatedMissNeeds.length > 0, 'no repeated-miss removal check was listed');
  const offeredWrongly = [];
  const needLost = [];
  for (const [need, broken, shownBy] of repeatedMissNeeds) {
    for (const status of ['running', 'queued']) {
      for (const order of ordersOf(['need breaks', 'Remove all clicked', 'structural scan'])) {
        const page = { runs: [], folders: healthyFolders, reopenGate: openReopenGate };
        const card = await mountCard(page);
        try {
          await selectAll(card);
          const steps = {
            'need breaks': async () => {
              Object.assign(page, broken);
              await card.settle();
            },
            'Remove all clicked': () => openRemoveAll(card),
            'structural scan': async () => {
              page.runs = [detectionRun(status, 'structural')];
              await card.settle();
            }
          };
          for (const step of order) await steps[step]();
          const offered = offeredRemovals(card);
          if (offered.length > 0)
            offeredWrongly.push(
              `${need}, structural scan ${status}, steps ${order.join(' then ')}: ${offered.join(', ')}`
            );
          // A running scan hides the rows and their selection box, so a logs need is read from the
          // box only while the scan waits.
          if ((shownBy !== 'selection' || status === 'queued') && !loadedNeedShown(card, shownBy))
            needLost.push(`${need}, structural scan ${status}, steps ${order.join(' then ')}`);
        } finally {
          card.unmount();
        }
      }
    }
  }
  assert.deepEqual(
    offeredWrongly,
    [],
    'with a repeated-miss scan loaded, the card offered a removal the server refuses for the logs or nginx'
  );
  assert.deepEqual(
    needLost,
    [],
    'with a repeated-miss scan loaded, the controls a structural scan leaves enabled dropped the logs or nginx need of the loaded scan'
  );
});

test('Remove all, Remove selected and an open Remove all confirm are disabled while a corruption scan runs, waits or stops', async () => {
  const offeredWrongly = [];
  for (const detectionMethod of ['repeated_miss', 'structural']) {
    for (const status of ['running', 'queued', 'canceling']) {
      for (const order of ordersOf(['Remove all clicked', 'scan'])) {
        const page = { runs: [], folders: healthyFolders, reopenGate: openReopenGate };
        const card = await mountCard(page);
        try {
          await selectAll(card);
          const steps = {
            'Remove all clicked': () => openRemoveAll(card),
            scan: async () => {
              page.runs = [detectionRun(status, detectionMethod)];
              await card.settle();
            }
          };
          for (const step of order) await steps[step]();
          const offered = offeredRemovals(card);
          if (offered.length > 0)
            offeredWrongly.push(
              `${detectionMethod} scan ${status}, steps ${order.join(' then ')}: ${offered.join(', ')}`
            );
        } finally {
          card.unmount();
        }
      }
    }
  }
  assert.deepEqual(
    offeredWrongly,
    [],
    'while a corruption scan ran, waited or stopped, the card offered a removal of the loaded scan'
  );
});
