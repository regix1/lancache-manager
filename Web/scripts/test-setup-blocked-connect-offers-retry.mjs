import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { EPIC, HELD_STATUS, openStep, refusalOf, refusedStep, XBOX } from './refused-sign-in.mjs';
import { setup } from './integration-sign-in.mjs';
import { settle } from './sign-in-ending.mjs';

/**
 * Somebody else's sign-in switches "Connect" off on the Epic and Xbox steps of the setup wizard.
 * The page turns it on again when the server says that sign-in ended. When that message is lost,
 * the box that gives the reason has a Retry: it asks the server again, stays while the other
 * sign-in still runs, and turns "Connect" on once it has ended. The same goes for "Submit" at the
 * Epic code step.
 */

const SIGN_IN_RUNS = 'errors.integration.loginInProgress';

/** The step opens while the other sign-in already runs, so nothing was pressed yet. */
const openBlocked = async (step) => {
  const server = setup();
  const free = server.status;
  server.status = { ...free, ...HELD_STATUS };
  return { ...(await openStep(step)), server, free };
};

const WAYS = {
  'the step opens while somebody else signs in': openBlocked,
  '"Connect" is refused because somebody else signs in': (step) => refusedStep(step, SIGN_IN_RUNS)
};

/**
 * The Epic code step whose code was refused because somebody else signs in. The status read after
 * the refusal fails, and the next one names the other sign-in, so the box already gives the reason.
 */
const openRefusedCode = async (step) => {
  const server = setup();
  const page = await openStep(step);
  await page.press(`${step.keys}.connectButton`);
  elementsIn(page.view.render(), {})
    .find((element) => element.type === 'input')
    .props.onChange({ target: { value: 'code-1' } });
  const own = server.status;
  const read = server.api.getEpicMappingAuthStatus;
  server.api.completeEpicMappingAuth = async () => {
    server.api.getEpicMappingAuthStatus = async () => {
      throw new TypeError('Failed to fetch');
    };
    throw refusalOf(SIGN_IN_RUNS);
  };
  await page.press(`${step.keys}.submitCode`);
  server.api.getEpicMappingAuthStatus = read;
  server.status = { ...own, ...HELD_STATUS, canCancel: false, attemptId: 'other' };
  globalThis.hubEmit('EpicAuthStatusChanged', {});
  await settle(page.view);
  assert.deepEqual(page.alerts(), [SIGN_IN_RUNS], 'the refused code is not on screen');
  return { ...page, server, free: own };
};

/** What a press on the Retry of the reason's box does, or null while no box has one. */
const retryIn = (page) => {
  for (const { type, props } of elementsIn(page.view.render())) {
    if (typeof props.onRetry === 'function') return props.onRetry;
    if (type.name === 'Button' && [props.children].flat().includes('common.retry'))
      return props.onClick;
  }
  return null;
};

for (const [step, control, label, ways] of [
  [EPIC, 'connectButton', '"Connect"', WAYS],
  [XBOX, 'connectButton', '"Connect"', WAYS],
  [EPIC, 'submitCode', '"Submit"', { 'a code is refused': openRefusedCode }]
])
  test(`the ${step.platform} step offers Retry while ${label} is off`, async () => {
    const wrong = [];
    for (const [way, open] of Object.entries(ways)) {
      const page = await open(step);
      const canPress = () => page.button(`${step.keys}.${control}`).disabled !== true;
      const read = `get${step.platform}MappingAuthStatus`;
      const answer = page.server.api[read];
      let reads = 0;
      page.server.api[read] = (...args) => {
        reads += 1;
        return answer(...args);
      };
      /** Presses Retry and tells whether the server was asked. */
      const retry = async () => {
        const press = retryIn(page);
        if (press === null) return 'no Retry is offered';
        const before = reads;
        press();
        await settle(page.view);
        return reads > before ? null : 'Retry did not ask the server';
      };
      try {
        assert.equal(canPress(), false, `${way}: ${label} is on`);
        const problem = (await retry()) ?? (canPress() ? `${label} came on too early` : null);
        if (problem !== null) {
          wrong.push(`${way}: ${problem}`);
          continue;
        }
        // The other sign-in ends, and the server's message about it is lost.
        page.server.status = page.free;
        const after = await retry();
        if (after !== null) wrong.push(`${way}, after one Retry: ${after}`);
        else if (!canPress()) wrong.push(`${way}: ${label} stayed off after Retry`);
      } finally {
        page.view.unmount();
      }
    }
    assert.deepEqual(wrong, [], `${label} is off with no way on:\n${wrong.join('\n')}`);
  });
