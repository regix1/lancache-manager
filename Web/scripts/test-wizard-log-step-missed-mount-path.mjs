import assert from 'node:assert/strict';
import test from 'node:test';
import { startWizard } from './log-processing-step.mjs';

test('a missed mount-timeout ending still names the silent log directory', async () => {
  const wizard = await startWizard({
    runs: new Map([
      [
        'op',
        {
          status: 'failed',
          error: 'errors.logs.mountNotAnswering',
          failedDatasource: 'alpha',
          context: { path: '/logs/nas' }
        }
      ]
    ])
  });
  assert.equal(wizard.view().spinner, true, 'the step shows its pass running before the timeout');

  wizard.server.processing = false;
  await wizard.advanceTo(40);

  assert.deepEqual(wizard.server.asked, ['op'], "the step read the pass's own run");
  const shown = wizard.view().texts.join(' ');
  assert.ok(
    shown.includes('errors.logs.mountNotAnswering') && shown.includes('/logs/nas'),
    `expected the missed mount-timeout ending to include errors.logs.mountNotAnswering and /logs/nas, got ${JSON.stringify(wizard.view().texts)}`
  );
  wizard.dispose();
});
