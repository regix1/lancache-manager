import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turn } from './component-hooks.mjs';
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
 * Two windows show the setup wizard's depot step while a Steam depot crawl runs. In the other
 * window the person picks GitHub instead, so the server ends the crawl as canceled and this window
 * gets its `DepotMappingComplete` with status `canceled`. The crawl has stopped: this window must
 * not go on drawing it as building, and it offers the same way back a failed crawl does, a press
 * that runs the crawl again, beside the choice to use GitHub.
 */

/** The running crawl after its canceled `DepotMappingComplete` (`handleDepotMappingComplete` in `PicsProgressContext.tsx`). */
const canceled = {
  ...running,
  isProcessing: false,
  status: 'canceled',
  stageKey: 'signalr.depotMapping.canceled',
  context: {},
  errorMessage: null
};

test('a depot crawl canceled from another window stops reading as building and offers a Retry', async () => {
  const wrong = await quietConsole(async () => {
    const live = mountStep(running);
    assert.ok(
      elementsIn(live.shown()).some(
        (element) => element.type === 'h3' && textsIn(element).join(' ') === BUILDING
      ),
      'a running crawl reads as building, or this check cannot see the header'
    );

    const step = mountStep(canceled);
    step.shown();
    const tree = step.shown();
    const found = [];

    const header = elementsIn(tree).find((element) => element.type === 'h3');
    if (header === undefined || textsIn(header).join(' ') === BUILDING)
      found.push(`the header still reads ${BUILDING} after the crawl was canceled`);
    if (
      elementsIn(tree).some((element) =>
        String(element.props.className ?? '').includes('animate-pulse')
      )
    )
      found.push('the header icon still pulses as if the crawl were running');

    const actions = elementsIn(tree).filter((element) => handlersOf(element).length > 0);
    assert.ok(
      actions.some((element) => textsIn(element).join(' ').includes(USE_GITHUB)),
      `the canceled step lost its ${USE_GITHUB} choice`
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
      found.push(
        `no action runs the crawl again: the step offers ${actions.length} action(s), ` +
          `${others.length} besides ${USE_GITHUB}, and none asks the server or the wizard to start it`
      );
    return found;
  });

  assert.deepEqual(wrong, [], 'a canceled depot crawl shows that it ended, with a Retry');
});
