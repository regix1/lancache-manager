import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import { BUILDING, mountProgress, mountRetryStep, running } from './pics-step.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { unionMembers } from './source-contracts.mjs';
import { parseSource } from './transpile-module.mjs';

/**
 * A Steam depot crawl has ended, and the server is still disconnecting from Steam. While it does, the server keeps its
 * busy flag, so `/api/depots/rebuild/progress` answers `isProcessing: true` beside the crawl's ending status. A read in
 * that window (a page load, a reconnect, or the read after the setup step's Retry) must still show the crawl as ended:
 * the setup step does not go back to drawing it as building. Every ending status the progress route can answer is
 * checked.
 */

/** Every status that ends a run and that the progress route can answer: the members of this rule. */
const endingStatuses = () => {
  const phases = unionMembers(
    parseSource('src/contexts/PicsProgressContext.types.ts'),
    'DepotScanPhase'
  );
  return unionMembers(parseSource('src/types/operations.ts'), 'TerminalOperationStatus').filter(
    (status) => phases.includes(status)
  );
};

/** The setup step's header after a page load whose progress read answers `answer`. */
const headerAfterLoad = async (answer) => {
  const page = mountProgress(null);
  const step = mountRetryStep(null, { usePicsProgress: () => page.shown() });
  try {
    page.shown();
    step.shown();
    assert.equal(page.reads.length, 1, 'the page load reads the crawl progress once');
    page.reads[0].resolve(reply(200, answer));
    await turns(4);
    page.shown();
    // The step marks a completed crawl in an effect, so its header shows on the next draw.
    step.shown();
    const header = elementsIn(step.shown()).find((element) => element.type === 'h3');
    return header === undefined ? null : textsIn(header).join(' ');
  } finally {
    page.unmount();
  }
};

test('a progress read that lands while an ended crawl still disconnects shows the crawl as ended', async (t) => {
  // A completed step moves the wizard on after a timer; this check reads the header before that.
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const statuses = endingStatuses();
  assert.ok(statuses.length > 0, 'no ending status found for the progress route');
  const wrong = await quietConsole(async () => {
    assert.equal(
      await headerAfterLoad(running),
      BUILDING,
      'a running crawl reads as building, or this check cannot see the header'
    );
    const found = [];
    for (const status of statuses) {
      const header = await headerAfterLoad({ ...running, isProcessing: true, status });
      if (header === BUILDING)
        found.push(
          `the crawl ended ${status}, but a read during its disconnect makes the step draw it as building again`
        );
    }
    return found;
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
