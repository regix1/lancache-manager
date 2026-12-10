import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import { mountCancelStep, running } from './pics-step.mjs';

/**
 * Canceling the PICS setup step while a crawl runs uses `Button` `loading` without disabling the
 * button, keeps the wizard on the step with a keyed alert if `cancelSteamKitRebuild` fails, and
 * steps back immediately without a server call when the crawl has already ended and is not retrying.
 */

test('canceling the depot step keeps the step open with an alert on failure, uses Button loading, and skips the server call once ended', async () => {
  const active = mountCancelStep({ ...running });
  try {
    const firstClick = active.cancelButton(active.shown()).props.onClick();
    const inFlightTree = active.shown();
    const inFlightCancel = active.cancelButton(inFlightTree);

    assert.equal(
      inFlightCancel.props.loading,
      true,
      'Cancel button must pass cancelInFlight to Button loading'
    );
    assert.ok(
      !inFlightCancel.props.disabled,
      'Cancel button must not pass cancelInFlight to DOM disabled'
    );
    const inlineSpinners = elementsIn(inFlightCancel.props.children).filter(
      (el) => el.type?.name === 'LoadingSpinner'
    );
    assert.equal(
      inlineSpinners.length,
      0,
      'Cancel button must not render a duplicate inline LoadingSpinner'
    );

    active.pendingCancel().reject(new Error('errors.depots.cancelFailed'));
    await quietConsole(() => firstClick);
    await turns(2);

    assert.equal(
      active.wizardCancelCount(),
      0,
      'a failed cancelSteamKitRebuild must not invoke onCancel and leave the running crawl'
    );
    const firstAlerts = active.alertsIn(active.shown());
    assert.equal(firstAlerts.length, 1, 'a failed cancel must show an inline alert');
    assert.ok(textsIn(firstAlerts[0]).join(' ').includes('errors.depots.cancelFailed'));
    assert.notEqual(firstAlerts[0].key, null, 'the cancel alert must carry an attempt key');

    const secondClick = active.cancelButton(active.shown()).props.onClick();
    active.pendingCancel().reject(new Error('errors.depots.cancelFailed'));
    await quietConsole(() => secondClick);
    await turns(2);

    const secondAlerts = active.alertsIn(active.shown());
    assert.equal(active.wizardCancelCount(), 0);
    assert.equal(secondAlerts.length, 1);
    assert.notEqual(
      secondAlerts[0].key,
      firstAlerts[0].key,
      'repeating a failed cancel must advance the alert key so assistive tech announces it again'
    );

    const thirdClick = active.cancelButton(active.shown()).props.onClick();
    active.pendingCancel().resolve({});
    await thirdClick;
    await turns(2);
    assert.equal(active.wizardCancelCount(), 1, 'a succeeded cancel invokes onCancel');
  } finally {
    active.unmount();
  }

  const ended = mountCancelStep({ ...running, isProcessing: false, status: 'failed' });
  try {
    await ended.cancelButton(ended.shown()).props.onClick();
    await turns(2);
    assert.equal(
      ended.apiCancelCount(),
      0,
      'Cancel on an ended crawl that is not retrying must not call cancelSteamKitRebuild'
    );
    assert.equal(ended.wizardCancelCount(), 1, 'Cancel on an ended crawl steps back immediately');
  } finally {
    ended.unmount();
  }
});
