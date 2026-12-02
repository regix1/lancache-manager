import assert from 'node:assert/strict';
import test from 'node:test';
import { turn } from './component-hooks.mjs';
import { elementsIn, textsIn } from './component-tree.mjs';
import {
  BUILDING,
  CANCEL_CALL,
  USE_GITHUB,
  WIZARD_PROPS,
  handlersOf,
  mountStep,
  running
} from './pics-step.mjs';

/**
 * The setup wizard's depot step while a Steam depot crawl runs, and after that crawl fails. A
 * failed crawl is not still building: the step says it failed and offers to run the crawl again
 * beside the choice to use GitHub instead.
 *
 * The shipped step runs on a hook store with every import standing in. Its props and the API
 * service record every call, so a Retry counts whether the step starts the crawl itself or hands
 * the request to the wizard through a prop.
 */

/** The same crawl after its failed `DepotMappingComplete` (`handleDepotMappingComplete` in `PicsProgressContext.tsx`). */
const failed = {
  ...running,
  isProcessing: false,
  status: 'failed',
  stageKey: 'signalr.depotMapping.failed',
  context: {},
  errorMessage: 'signalr.depotMapping.failed'
};

test('a failed depot crawl says it failed and offers to run it again beside GitHub', async () => {
  const consoleError = console.error;
  console.error = () => undefined;
  try {
    const live = mountStep(running);
    const liveTree = live.shown();
    assert.ok(
      elementsIn(liveTree).some(
        (element) => element.type === 'h3' && textsIn(element).join(' ') === BUILDING
      ),
      'a running crawl reads as building, or this check cannot see the header'
    );

    const step = mountStep(failed);
    step.shown();
    const tree = step.shown();
    const wrong = [];

    const header = elementsIn(tree).find((element) => element.type === 'h3');
    if (header === undefined || textsIn(header).join(' ') === BUILDING)
      wrong.push(`the header still reads ${BUILDING} after the crawl failed`);
    if (
      elementsIn(tree).some((element) =>
        String(element.props.className ?? '').includes('animate-pulse')
      )
    )
      wrong.push('the header icon still pulses as if the crawl were running');

    const actions = elementsIn(tree).filter((element) => handlersOf(element).length > 0);
    assert.ok(
      actions.some((element) => textsIn(element).join(' ').includes(USE_GITHUB)),
      `the failed step lost its ${USE_GITHUB} choice`
    );
    const others = actions.filter((element) => !textsIn(element).join(' ').includes(USE_GITHUB));
    const starts = [];
    for (const action of others) {
      step.calls.length = 0;
      for (const press of handlersOf(action))
        press({ preventDefault: () => undefined, stopPropagation: () => undefined });
      for (let round = 0; round < 4; round += 1) await turn();
      starts.push(
        ...step.calls.filter(
          (call) =>
            call !== `api.${CANCEL_CALL}` && !WIZARD_PROPS.some((name) => call === `props.${name}`)
        )
      );
    }
    if (starts.length === 0)
      wrong.push(
        `no action runs the crawl again: the step offers ${actions.length} action(s), ` +
          `${others.length} besides ${USE_GITHUB}, and none asks the server or the wizard to start it`
      );

    assert.deepEqual(wrong, [], 'a failed depot crawl shows its failure with a Retry');
  } finally {
    console.error = consoleError;
  }
});
