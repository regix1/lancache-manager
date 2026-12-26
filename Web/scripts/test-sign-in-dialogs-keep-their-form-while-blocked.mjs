import assert from 'node:assert/strict';
import {
  FREE,
  HELD,
  openCodeStep,
  openIntegrations,
  PLATFORMS
} from './integration-sign-in-page.mjs';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * The manager's own sign-in dialogs on Management > Integrations in the built app, when signing in
 * stops being possible while one is open: somebody else starts to sign in, or the status cannot be
 * read. The step on screen stays as it is, with what was typed, and only its button becomes Retry.
 * Retry asks the server again, so the dialog also gets on when the message about the end is lost.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const RETRY = t('common.retry');
const FAILED = 'modals.xboxAuth.errors.loginFailed';

/** Each dialog at its first step: its button, and what the step shows. */
const FIRST_STEPS = {
  Steam: {
    send: 'modals.steamAuth.actions.login',
    opener: '.steam-integration .mgmt-row__actions button',
    prompt: 'modals.steamAuth.signInTitle',
    typed: { 'input[type="text"]': 'alice', 'input[type="password"]': 'secret' }
  },
  Epic: {
    send: 'modals.epicAuth.actions.continue',
    opener: `button:has-text("${t('management.sections.integrations.epicDaemonStatus.loginButton')}")`,
    prompt: 'modals.epicAuth.signInTitle',
    typed: {}
  },
  Xbox: {
    send: 'modals.xboxAuth.actions.continue',
    opener: `button:has-text("${t('management.sections.integrations.xboxDaemonStatus.loginButton')}")`,
    prompt: 'modals.xboxAuth.signInTitle',
    typed: {}
  }
};

const promptIn = (dialog, key) => dialog.getByRole('heading', { name: t(key), exact: true });

/** Opens the dialog of `platform` at its first step; the Epic and Xbox ones open with a start, which fails. */
const openFirstStep = async (browser, width, platform) => {
  const { opener, prompt, typed } = FIRST_STEPS[platform];
  const { status, posts } = PLATFORMS[platform];
  const server = { status: FREE, reads: 0 };
  const own = {
    [`GET ${status}`]: (route) => {
      server.reads += 1;
      return route.fulfill({ json: server.status });
    }
  };
  for (const path of posts)
    own[`POST ${path}`] = (route) =>
      route.fulfill({ status: 400, json: { error: 'refused', stageKey: FAILED } });
  const opened = await openIntegrations(browser, width, own);
  const { page, dialog } = opened;
  const button = page.locator(opener).locator('visible=true').first();
  await button.scrollIntoViewIfNeeded();
  await button.click();
  await promptIn(dialog, prompt).waitFor();
  for (const [field, text] of Object.entries(typed)) await dialog.locator(field).fill(text);
  await page.evaluate(settle);
  return { ...opened, server };
};

/** What the first step shows, and how tall the step and the dialog are. */
const readStep = async ({ page, dialog }, { prompt, typed }) => {
  await page.evaluate(settle);
  const fields = {};
  for (const field of Object.keys(typed)) {
    const input = dialog.locator(field);
    fields[field] = (await input.count()) === 1 ? await input.inputValue() : 'gone';
  }
  return {
    prompt: await promptIn(dialog, prompt).count(),
    fields,
    step: (await dialog.locator('.login-states').boundingBox()).height,
    dialog: (await dialog.boundingBox()).height
  };
};

const retryOf = ({ dialog }) => dialog.getByRole('button', { name: RETRY, exact: true });

for (const platform of Object.keys(FIRST_STEPS))
  browserTest(
    `the ${platform} dialog keeps its form and offers Retry when somebody else signs in`,
    async (browser) => {
      const step = FIRST_STEPS[platform];
      const wrong = [];
      for (const width of [1440, 390]) {
        const opened = await openFirstStep(browser, width, platform);
        const { context, dialog, hub, server, button } = opened;
        try {
          const before = await readStep(opened, step);
          assert.deepEqual(before.fields, step.typed);
          server.status = HELD;
          hub.send(`${platform}AuthStatusChanged`, {});
          await dialog.getByText(t('errors.integration.loginInProgress')).first().waitFor();
          const held = await readStep(opened, step);
          if (held.prompt !== before.prompt) wrong.push(`${width} px: the heading went`);
          for (const [field, text] of Object.entries(held.fields))
            if (text !== step.typed[field]) wrong.push(`${width} px: ${field} is ${text}`);
          if (Math.abs(held.step - before.step) > SLACK_PX)
            wrong.push(`${width} px: the step went from ${before.step} to ${held.step} px`);
          if (held.dialog < before.dialog - SLACK_PX)
            wrong.push(`${width} px: the dialog went from ${before.dialog} to ${held.dialog} px`);

          if ((await retryOf(opened).count()) === 0) {
            wrong.push(`${width} px: no Retry is offered`);
            continue;
          }
          // The other sign-in ends, and the message about it is lost.
          server.status = FREE;
          const reads = server.reads;
          await retryOf(opened).click();
          await waitFor(() => server.reads > reads, 'Retry did not ask the server');
          await button(step.send).waitFor();
          const after = await readStep(opened, step);
          assert.deepEqual(after.fields, step.typed, 'the typed text did not stay');
          assert.equal(await button(step.send).isEnabled(), true, 'signing in stayed off');
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], wrong.join('\n'));
    }
  );

/** Opens the Steam dialog at the step that waits for the approval on the phone. */
const openPhoneStep = async (browser, width) => {
  const { status, posts, cancel } = PLATFORMS.Steam;
  let attemptId = null;
  const opened = await openIntegrations(browser, width, {
    [`GET ${status}`]: (route) =>
      route.fulfill({
        json: attemptId === null ? FREE : { ...HELD, attemptId, canCancel: true }
      }),
    [`POST ${posts[0]}`]: async (route) => {
      attemptId = route.request().postDataJSON().attemptId;
      // The answer comes once the phone approved, which it does not here.
      await new Promise(() => undefined);
    },
    [cancel]: (route) => route.fulfill({ json: { message: 'ok' } })
  });
  const { page, dialog } = opened;
  await PLATFORMS.Steam.open(opened, 'integrations');
  await dialog.getByText(t('modals.steamAuth.mobileConfirmation.title')).waitFor();
  await page.evaluate(settle);
  return { ...opened, box: null, submit: null };
};

/** The later step of each dialog, where the attempt on screen is the person's own. */
const LATER_STEPS = {
  'the Epic code step': [
    'Epic',
    (browser, width) => openCodeStep(browser, width, { platform: 'Epic' })
  ],
  'the Xbox code step': [
    'Xbox',
    (browser, width) => openCodeStep(browser, width, { platform: 'Xbox' })
  ],
  'the Steam email code step': ['Steam', (browser, width) => openCodeStep(browser, width)],
  'the Steam phone step': ['Steam', openPhoneStep]
};

for (const [name, [platform, open]] of Object.entries(LATER_STEPS))
  browserTest(`${name} offers Retry after a failed status read`, async (browser) => {
    const wrong = [];
    for (const width of [1440, 390]) {
      const opened = await open(browser, width);
      const { context, page, dialog, hub, box, submit } = opened;
      try {
        let failing = true;
        let failed = 0;
        let answered = 0;
        await page.route(`**${PLATFORMS[platform].status}*`, (route) => {
          if (!failing) {
            answered += 1;
            return route.fallback();
          }
          failed += 1;
          return route.fulfill({ status: 500, json: {} });
        });
        const height = async () => (await dialog.locator('.login-states').boundingBox()).height;
        const before = await height();
        hub.send(`${platform}AuthStatusChanged`, {});
        await waitFor(() => failed > 0, 'the status was not read again');
        await dialog.getByText(t('errors.integration.statusUnavailable')).first().waitFor();
        await page.evaluate(settle);
        if (Math.abs((await height()) - before) > SLACK_PX)
          wrong.push(`${width} px: the step went from ${before} to ${await height()} px`);
        if (box !== null && (await box.count()) === 0) wrong.push(`${width} px: the code box went`);
        if ((await retryOf(opened).count()) === 0) {
          wrong.push(`${width} px: no Retry is offered`);
          continue;
        }
        failing = false;
        await retryOf(opened).click();
        await waitFor(() => answered > 0, 'Retry did not ask the server');
        await retryOf(opened).waitFor({ state: 'detached' });
        await page.evaluate(settle);
        if (box !== null) assert.equal(await box.inputValue(), 'LATE1', 'the typed code is gone');
        if (submit) assert.equal(await submit.isEnabled(), true, 'the code cannot be sent');
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });
