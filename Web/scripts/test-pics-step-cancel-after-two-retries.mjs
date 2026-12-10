import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { buttonLabeled } from './component-tree.mjs';
import { ApiError } from './failure-attempt.mjs';
import { crawlServer, failed, mountCancelStep, running } from './pics-step.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * On the setup wizard's depot step after a crawl failed, the person presses Retry. While that start
 * request is out, a progress read reports a failed crawl with a new `startTime`, so Retry can be
 * pressed again, and the person presses it. Then "Cancel and use GitHub" is pressed. Whichever
 * order the two starts answer, the cancel is pressed and the cancel answers, the wizard never
 * leaves the depot step for the GitHub path while a Steam crawl a Retry asked for is left running.
 */

// A progress read reporting a failed crawl with a distinct start time, allowing a second Retry.
const failedOnRead = { ...failed, status: 'failed', startTime: '2026-12-08T00:00:01Z' };

const STEPS = ['first start answers', 'cancel pressed', 'second start answers', 'cancel answers'];
// A cancel answers only after it was pressed, and the server answers the two starts in the order it
// took them, the first press's start first.
const ORDERS = ordersOf(STEPS).filter(
  (order) =>
    order.indexOf('cancel pressed') < order.indexOf('cancel answers') &&
    order.indexOf('first start answers') < order.indexOf('second start answers')
);

// The second press's start answers first, and the first press's start, sent earlier, answers only
// after the cancel has: its crawl begins once the person has already left.
const SECOND_START_FIRST = [
  'second start answers',
  'cancel pressed',
  'cancel answers',
  'first start answers'
];

/** What went wrong in each of `orders`, one line per order that left a crawl running. */
const leftRunning = async (orders) => {
  const broken = [];
  for (const order of orders) {
    const server = crawlServer();
    const step = mountCancelStep(failed, { ApiError, ApiService: server.api });
    const pressed = [];
    try {
      pressed.push(buttonLabeled(step.shown(), 'common.retry').props.onClick());
      await turns(2);
      step.setProgress(failedOnRead);
      pressed.push(buttonLabeled(step.shown(), 'common.retry').props.onClick());
      await turns(2);
      step.shown();
      const [firstStart, secondStart] = server.held;
      assert.ok(secondStart, 'the second Retry press sent no start request');
      const answerStart = (request) => {
        if (!server.held.includes(request)) return;
        server.answer(request);
        // The crawl that start began announces itself to the step.
        step.setProgress({ ...running });
      };
      for (const name of order) {
        if (name === 'first start answers') answerStart(firstStart);
        if (name === 'second start answers') answerStart(secondStart);
        if (name === 'cancel pressed') {
          pressed.push(step.cancelButton(step.shown()).props.onClick());
        }
        if (name === 'cancel answers') {
          const cancel = server.held.find(
            (request) => request !== firstStart && request !== secondStart
          );
          if (cancel) server.answer(cancel);
        }
        await quietConsole(() => turns(4));
        step.shown();
      }
      // Any request the step sends after these steps is answered at once.
      for (let pass = 0; pass < 5 && server.held.length > 0; pass += 1) {
        server.answer(server.held[0]);
        await quietConsole(() => turns(4));
        step.shown();
      }
      await quietConsole(() => Promise.allSettled(pressed));
      await turns(2);
      step.shown();
      if (step.wizardCancelCount() > 0 && server.crawlRunning) {
        broken.push(
          `order ${order.join(' -> ')}: the wizard left the depot step for GitHub while a Steam crawl a Retry started is still running`
        );
      }
    } finally {
      step.unmount();
    }
  }
  return broken;
};

test('Cancel pressed after two overlapping Retry presses never leaves the depot step with a crawl running', async () => {
  const broken = await leftRunning(ORDERS);
  assert.deepEqual(broken, [], broken.join('\n'));
});

test('Cancel pressed after the second Retry start answered never leaves the first start to begin a crawl', async () => {
  const broken = await leftRunning([SECOND_START_FIRST]);
  assert.deepEqual(broken, [], broken.join('\n'));
});
