import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, errorAlertsIn, textsIn, withStubs } from './component-tree.mjs';
import { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } from './status-word-mounts.mjs';
import { make } from './transpile-module.mjs';

/**
 * A Recheck on the setup permissions step keeps the last results and the message that holds
 * Recheck on screen while the new check runs, with Recheck busy; only the very first check shows
 * the "checking" cards. A Recheck that fails with the same text draws a new failure box, so it is
 * announced again. The "From this device" card's Retry shows busy while a re-probe runs.
 */

const STEP = 'src/components/initialization/steps/PermissionsCheckStep.tsx';
const KEYS = 'initialization.permissionsCheck';
const FAILED = `${KEYS}.failedToCheck`;

const answered = {
  cacheExist: true,
  cacheWritable: true,
  cacheReadOnly: false,
  cachePath: '/cache',
  logsExist: true,
  logsWritable: true,
  logsReadOnly: false,
  logsPath: '/logs',
  dockerSocketAvailable: true,
  timedOut: false,
  error: null
};

const failed = {
  ...answered,
  cacheWritable: false,
  logsWritable: false,
  cachePath: '',
  logsPath: '',
  dockerSocketAvailable: false,
  error: FAILED
};

/** The shipped step, drawn on the permissions the test sets. */
const mountStep = () => {
  const { hooks, draw, unmount } = hookStore();
  let permissions = { ...answered, checkingPermissions: true, reload: () => undefined };
  const Step = make(
    STEP,
    'PermissionsCheckStep',
    withStubs(STEP, {
      React: { ...React, ...hooks },
      STATUS_SURFACE_CLASSES,
      VARIANT_BY_STATUS,
      useTranslation: () => ({ t: (key) => key }),
      useDirectoryPermissions: () => permissions
    })
  );
  // React draws a component again at once when a draw sets its state, before anything is shown.
  const view = () => {
    draw(() => Step({ onComplete: () => undefined }));
    return draw(() => Step({ onComplete: () => undefined }));
  };
  return {
    unmount,
    set: (next) => {
      permissions = { ...permissions, ...next };
      return view();
    }
  };
};

test('a Recheck keeps the last results and the failure with its busy Recheck drawn', () => {
  const step = mountStep();
  try {
    const first = step.set({});
    assert.ok(
      textsIn(first).includes(`${KEYS}.checking`),
      'the first check shows its cards checking'
    );

    const failure = step.set({ ...failed, checkingPermissions: false });
    const [firstBox] = errorAlertsIn(failure);
    assert.ok(firstBox, 'the failed check draws its failure');

    const rechecking = step.set({ checkingPermissions: true });
    assert.ok(
      !textsIn(rechecking).includes(`${KEYS}.checking`),
      'a Recheck put the cards back to checking'
    );
    const [keptBox] = errorAlertsIn(rechecking);
    assert.ok(keptBox, 'a Recheck removed the failure it showed');
    assert.equal(
      buttonLabeled(keptBox.props.action, `${KEYS}.recheck`).props.loading,
      true,
      'Recheck is not busy while it runs'
    );

    const repeat = step.set({ checkingPermissions: false });
    assert.notEqual(
      errorAlertsIn(repeat)[0].key,
      firstBox.key,
      'a Recheck that failed the same way kept the same failure box, so it is not announced'
    );
  } finally {
    step.unmount();
  }
});

test('a Recheck after a good check keeps the summary and its busy Recheck drawn', () => {
  const step = mountStep();
  try {
    step.set({});
    const good = step.set({ ...answered, checkingPermissions: false });
    assert.ok(textsIn(good).includes(`${KEYS}.allGood`), 'the good check draws its summary');

    const rechecking = step.set({ checkingPermissions: true });
    assert.ok(textsIn(rechecking).includes(`${KEYS}.allGood`), 'a Recheck removed the summary');
    assert.ok(
      !textsIn(rechecking).includes(`${KEYS}.checking`),
      'a Recheck put the cards back to checking'
    );
    assert.equal(
      buttonLabeled(rechecking, `${KEYS}.recheck`)?.props.loading,
      true,
      'Recheck is gone or not busy while it runs'
    );
  } finally {
    step.unmount();
  }
});

const PROBE_CARD = 'src/components/features/management/status-check/ClientProbeCard.tsx';

test('the From this device card shows its Retry busy while a re-probe runs', () => {
  const Card = make(
    PROBE_CARD,
    'ClientProbeCard',
    withStubs(PROBE_CARD, {
      React,
      useTranslation: () => ({ t: (key) => key }),
      useCopyFeedback: () => [false, () => undefined]
    })
  );
  const tree = Card({
    state: { status: 'unreachable', servedBy: null },
    onRetry: () => undefined,
    retrying: true,
    hostHeartbeatVerified: false
  });
  assert.equal(
    buttonLabeled(tree, 'management.sections.statusCheck.probeRetry')?.props.loading,
    true,
    'Retry is gone or not busy while the re-probe runs'
  );
});
