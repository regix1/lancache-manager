import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { buttonLabeled } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { crawlServer, failed, mountCancelStep } from './pics-step.mjs';

/**
 * On the setup wizard's depot step after a crawl failed, the person presses Retry and then
 * "Cancel and use GitHub" while Retry's start request is still out. Whichever request the server
 * answers first, the wizard never leaves the depot step for the GitHub path while the Steam crawl
 * that Retry asked for is left running.
 */

const ORDERS = [
  ['start', 'cancel'],
  ['cancel', 'start']
];

test('Cancel pressed while Retry is starting a crawl never leaves the depot step with that crawl running', async () => {
  const broken = [];
  for (const order of ORDERS) {
    const server = crawlServer();
    const step = mountCancelStep(failed, { ApiError, ApiService: server.api });
    try {
      const retry = buttonLabeled(step.shown(), 'common.retry').props.onClick();
      await turns(2);
      const cancel = step.cancelButton(step.shown()).props.onClick();
      await turns(2);
      const [start, stop] = server.held;
      const requests = { start, cancel: stop };
      for (const name of order) {
        if (requests[name] && server.held.includes(requests[name])) {
          server.answer(requests[name]);
        }
        await quietConsole(() => turns(4));
      }
      // Any request the step sends after both answers is answered at once.
      for (let pass = 0; pass < 5 && server.held.length > 0; pass += 1) {
        server.answer(server.held[0]);
        await quietConsole(() => turns(4));
      }
      await quietConsole(() => Promise.allSettled([retry, cancel]));
      await turns(2);
      step.shown();
      if (step.wizardCancelCount() > 0 && server.crawlRunning) {
        broken.push(
          `answers in order ${order.join(' then ')}: the wizard left the depot step for GitHub while the Steam crawl Retry started is still running`
        );
      }
    } finally {
      step.unmount();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
