import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DIALOG,
  FREE,
  openCodeStep,
  RECOVERABLE,
  saysRunning
} from './integration-sign-in-page.mjs';
import { waitFor, waitForDialogClosed } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The Steam and Epic sign-ins of Management > Integrations, with a code that came too late. The server ends the
 * attempt, pushes that end and refuses the code, and the page's status read can land before, between or after them. In
 * every order the dialog goes from the code step to its first step with the failure in one step: it never says a
 * sign-in is still running, its fields are free at once, its height changes once, and the time left on the sign-in goes
 * with the code step. A dialog the person cancels fades out as it stood. A refusal that keeps the sign-in keeps the time.
 */

const t = translator('en');
const FIRST_STEP = {
  Steam: 'modals.steamAuth.actions.login',
  Epic: 'modals.epicAuth.actions.continue'
};

/** The order in which the page learns of the end. `read` lets every status read asked so far answer. */
const ORDERS = [
  ['push', 'read', 'answer', 'read'],
  ['push', 'answer', 'read'],
  ['answer', 'push', 'read'],
  ['answer', 'read', 'push', 'read']
];

/** The start of "Expires in 4m 59s", which stands beside a sign-in that waits for its code. */
const TIME_LEFT = t('prefill.persistent.loginTimeRemaining', { time: '' }).trim();
const REFUSED = t('prefill.auth.signInRefused');

/** In the page: notes the dialog's height, lines and field states in each frame that changes one of them. */
const watchDialog = ({ dialog, running, timeLeft, refused }) => {
  const seen = [];
  globalThis.dialogSeen = seen;
  const note = () => {
    const box = globalThis.document.querySelector(dialog);
    if (box) {
      const now = {
        height: box.offsetHeight,
        saysRunning: box.textContent.includes(running),
        timeAfterRefusal: box.textContent.includes(refused) && box.textContent.includes(timeLeft),
        locked: [...box.querySelectorAll('input')].some((field) => field.disabled)
      };
      if (JSON.stringify(now) !== JSON.stringify(seen.at(-1))) seen.push(now);
    }
    globalThis.requestAnimationFrame(note);
  };
  note();
};

const watch = (page) =>
  page.evaluate(watchDialog, {
    dialog: DIALOG,
    running: t('errors.integration.loginInProgress'),
    timeLeft: TIME_LEFT,
    refused: REFUSED
  });

const frames = (page, count) =>
  page.evaluate(async (left) => {
    for (let frame = 0; frame < left; frame += 1)
      await new Promise((resolve) => globalThis.requestAnimationFrame(resolve));
  }, count);

/** Sends the late code and lets the page learn of the end in `order`; returns what the dialog drew. */
const driveLateCode = async (browser, width, order, options) => {
  const opened = await openCodeStep(browser, width, options);
  const { context, page, hub, server, dialog, button, sendCode } = opened;
  try {
    server.holdReads = true;
    await dialog.getByText(TIME_LEFT).waitFor();
    await watch(page);
    await sendCode();
    const ended = server.attemptId;
    server.attemptId = null;
    for (const step of order) {
      if (step === 'push') hub.send('IntegrationLoginEnded', { attemptId: ended });
      else if (step === 'answer') server.code.resolve('refused');
      else {
        await waitFor(() => server.reads.length > 0, 'the page asked for no status read');
        for (const read of server.reads.splice(0)) read.resolve();
      }
      // Long enough for a frame with a wrong line or a second height to be drawn.
      await frames(page, 12);
    }
    await dialog.getByText(REFUSED).waitFor();
    await button(FIRST_STEP[options.platform]).waitFor();
    await page.evaluate(settle);
    return await page.evaluate(() => globalThis.dialogSeen);
  } finally {
    await context.close();
  }
};

for (const platform of ['Steam', 'Epic']) {
  test(`${platform}: a sign-in canceled at its code step fades out as it stood`, async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390]) {
        const { context, page, server, button } = await openCodeStep(browser, width, { platform });
        try {
          server.holdReads = true;
          await watch(page);
          await button('common.cancel').click();
          await waitForDialogClosed(page);
          const seen = await page.evaluate(() => globalThis.dialogSeen);
          assert.equal(seen.length, 1, `${width} px: ${JSON.stringify(seen)}`);
        } finally {
          await context.close();
        }
      }
    });
  });

  test(`${platform}: two sign-ins that end before the first status read are both over`, async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390]) {
        const opened = await openCodeStep(browser, width, { platform });
        const { context, page, server, button, sendCode, startAgain } = opened;
        try {
          server.holdReads = true;
          for (const time of ['first', 'second']) {
            if (time === 'second') await startAgain();
            await sendCode();
            server.attemptId = null;
            if (time === 'second') await watch(page);
            server.code.resolve('refused');
            await button(FIRST_STEP[platform]).waitFor();
            await page.evaluate(settle);
          }
          const seen = await page.evaluate(() => globalThis.dialogSeen);
          assert.ok(
            seen.every((frame) => !frame.saysRunning && !frame.locked),
            `${width} px: ${JSON.stringify(seen)}`
          );
          assert.equal(await saysRunning(page), false, `${width} px: the card behind the dialog`);
        } finally {
          await context.close();
        }
      }
    });
  });

  test(`${platform}: a code that came too late ends the sign-in in one step, in every order of push, answer and status read`, async () => {
    await withBrowser(async (browser) => {
      const broken = [];
      for (const width of [1440, 390]) {
        for (const [who, free] of [
          ['own account', FREE],
          ['recovered account', RECOVERABLE]
        ]) {
          for (const order of ORDERS) {
            const seen = await driveLateCode(browser, width, order, { platform, free });
            const heights = seen
              .map(({ height }) => height)
              .filter((height, index, all) => height !== all[index - 1]);
            const running = seen.some((frame) => frame.saysRunning);
            const locked = seen.some((frame) => frame.locked);
            const timed = seen.some((frame) => frame.timeAfterRefusal);
            if (running || locked || timed || heights.length !== 2)
              broken.push(
                `${width} px, ${who}, ${order.join(' > ')}: heights ${heights.join(' > ')}, ` +
                  `"already in progress" ${running ? 'shown' : 'not shown'}, fields ${locked ? 'locked' : 'free'}, ` +
                  `time left ${timed ? 'shown' : 'gone'}`
              );
          }
        }
      }
      assert.deepEqual(broken, [], broken.join('\n'));
    });
  });
}
