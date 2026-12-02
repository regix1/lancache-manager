import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { buttonLabeled, textsIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { failed, mountCancelStep, running } from './pics-step.mjs';
import { compileTree, moduleUrl } from './transpile-module.mjs';

/**
 * Cancel on the setup wizard's depot step while the page still shows the crawl running, when the
 * server answers that no crawl is running (it already ended): the wizard leaves the step with no
 * error, as it does when the step already shows the crawl ended. A cancel failure shown earlier is
 * gone once a Retry starts a new crawl.
 */

const { ApiError, buildApiError } = await import(
  await compileTree('../src/services/apiError.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

/** The reply `DELETE /api/depots/rebuild` sends when no crawl is running. */
const noActiveRebuild = () =>
  buildApiError(
    new Response(
      JSON.stringify({
        error: 'No active rebuild to cancel',
        stageKey: 'errors.depot.noActiveRebuild'
      }),
      { status: 404, headers: { 'Content-Type': 'application/json' } }
    )
  );

test('Cancel on the depot step leaves the step when the crawl already ended, and a new crawl clears an old cancel failure', async () => {
  const broken = [];

  const ended = mountCancelStep({ ...running }, { ApiError });
  try {
    const click = ended.cancelButton(ended.shown()).props.onClick();
    ended.pendingCancel().reject(await noActiveRebuild());
    await quietConsole(() => click);
    await turns(2);
    const alerts = ended.alertsIn(ended.shown());
    if (ended.wizardCancelCount() !== 1) {
      broken.push('Cancel answered "no active rebuild" kept the wizard on the depot step');
    }
    if (alerts.length > 0) {
      broken.push(
        `Cancel answered "no active rebuild" showed an error: ${textsIn(alerts[0]).join(' ')}`
      );
    }
  } finally {
    ended.unmount();
  }

  const crawl = deferred();
  const retried = mountCancelStep(
    { ...running },
    {
      ApiError,
      ApiService: {
        cancelSteamKitRebuild: () => Promise.reject(new Error('errors.depots.cancelFailed')),
        triggerSteamKitRebuild: () => crawl.promise
      }
    }
  );
  try {
    await quietConsole(() => retried.cancelButton(retried.shown()).props.onClick());
    await turns(2);
    assert.equal(retried.alertsIn(retried.shown()).length, 1, 'a failed cancel shows its error');
    retried.setProgress({ ...failed });
    const retry = buttonLabeled(retried.shown(), 'common.retry').props.onClick();
    crawl.resolve({ started: true });
    await retry;
    await turns(2);
    retried.setProgress({ ...running, startTime: '2026-11-30T00:05:00Z', processedApps: 10 });
    const after = retried.alertsIn(retried.shown());
    if (after.length > 0) {
      broken.push(
        `the old cancel failure still shows after Retry started a new crawl: ${textsIn(after[0]).join(' ')}`
      );
    }
  } finally {
    retried.unmount();
  }

  assert.deepEqual(broken, [], broken.join('\n'));
});
