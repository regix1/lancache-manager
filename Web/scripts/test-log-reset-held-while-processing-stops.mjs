import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountSection } from './log-sources-section.mjs';
import {
  loadNotificationModules,
  moduleUrl,
  operationBusyFor,
  operationRunRow,
  pushRun
} from './transpile-module.mjs';

/**
 * Management > Logs & Cache, Log sources, while a log processing pass runs and while it is being
 * stopped. The server refuses a log position reset until the pass has ended, the stop included, so
 * every Reposition control in the section (the header menu's and each log source's) stays disabled
 * with a reason for that whole time.
 *
 * The shipped section is drawn whole; its run list comes from the shipped run store and its busy
 * flags from the shipped `useOperationBusy`.
 */

const REPOSITION = 'management.datasources.reposition';

const modules = await loadNotificationModules(
  moduleUrl('export default { t: (key) => key, exists: () => true };')
);

/** The run list the section reads after the server announced its log processing pass. */
const runsWithPass = (status) =>
  modules.deriveRuns(
    pushRun(
      modules,
      modules.createRunStoreState(),
      operationRunRow('log-pass', {
        operationType: 'logProcessing',
        name: 'Log Processing',
        status
      })
    )
  );

const positions = [
  {
    datasource: 'default',
    position: 400,
    totalLines: 1000,
    logPath: '/logs/access.log',
    enabled: true,
    sourceCount: 1
  }
];

test('every Reposition control stays disabled with a reason until a stopped pass has ended', async () => {
  for (const status of ['running', 'canceling']) {
    const runs = runsWithPass(status);
    assert.deepEqual(
      runs.map((run) => [run.type, run.status]),
      [['log_processing', status]],
      'the run store did not list the pass'
    );

    const section = mountSection(true, {
      useOperationBusy: (options) => operationBusyFor(options, runs)
    });
    try {
      await section.settle();
      section.reads[0].resolve(positions);
      await section.settle();

      // The header menu draws its items through a render function, walked with a close stand-in.
      const gates = elementsIn(section.drawOnce(), () => undefined).filter(
        (element) =>
          element.type?.name === 'DisabledActionGate' && element.props.label === REPOSITION
      );
      assert.ok(gates.length > 0, 'the section drew no Reposition control');
      assert.deepEqual(
        gates.map((gate) => ({
          disabled: gate.props.disabled === true,
          reasonShown: typeof gate.props.reason === 'string' && gate.props.reason.length > 0
        })),
        gates.map(() => ({ disabled: true, reasonShown: true })),
        `with the log processing pass ${status}, a Reposition control is offered that the server refuses`
      );
    } finally {
      section.unmount();
    }
  }
});
