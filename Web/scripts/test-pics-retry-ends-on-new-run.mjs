import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { failed as failedCrawl, mountRetryStep } from './pics-step.mjs';

/**
 * Retry on a failed depot crawl shows busy until a new run shows up. The new run can carry the
 * same start time as the failed one: a progress read carries no start time at all, so a failed
 * run and the next one read back from the server both hold none. The busy ends on the new run
 * itself, not on a changed start time.
 */

test('Retry stops showing busy when a new run starts with the same start time', async () => {
  const failed = (startTime) => ({ ...failedCrawl, startTime });
  for (const startTime of [undefined, '2026-11-24T10:00:00.000Z']) {
    const box = { progress: failed(startTime) };
    const step = mountRetryStep(box);
    step.retry().props.onClick();
    assert.equal(step.retry().props.loading, true, 'Retry shows busy while its request is out');

    // The new run fails at once; its start and end land in one update with the old start time.
    box.progress = failed(startTime);
    step.rebuild.resolve({ started: true });
    await turns(3);
    assert.equal(
      step.retry().props.loading,
      false,
      `Retry still shows busy after the new run ended (start time ${startTime})`
    );
  }
});
