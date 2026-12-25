import assert from 'node:assert/strict';
import test from 'node:test';
import { FREE, openCodeStep, openIntegrations, RECOVERABLE } from './integration-sign-in-page.mjs';
import { waitFor, waitForDialogClosed } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * A code request the server refuses before it looks at the sign-in, for too many requests or because another job runs.
 * The sign-in stays open on the server, so the page stays at the code step with the reason and the typed code: the
 * person can send the code again or cancel. A general failure says nothing about the sign-in, so the page asks the
 * server whether it still runs.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const UNEXPECTED = { status: 500, stageKey: 'errors.http.unexpected' };
const TOKEN = { status: 400, stageKey: 'errors.antiforgery.tokenMismatch' };
const IN_PROGRESS = { status: 409, stageKey: 'errors.integration.loginInProgress' };

/** The refusals each platform's code request can get while the server keeps the sign-in. */
const KEPT = {
  Steam: [
    { status: 429, stageKey: 'errors.rateLimit.tooManyRequests' },
    IN_PROGRESS,
    TOKEN,
    UNEXPECTED
  ],
  // The refresh that refuses the code runs with the saved login the person takes over.
  Epic: [
    {
      status: 409,
      stageKey: 'errors.epic.authInProgress',
      free: { ...RECOVERABLE, isAuthenticated: true }
    },
    TOKEN,
    UNEXPECTED
  ]
};
const FIRST_STEP = {
  Steam: 'modals.steamAuth.actions.login',
  Epic: 'modals.epicAuth.actions.continue'
};

const browserTest = (name, run) =>
  test(name, { skip: !process.env.PLAYWRIGHT_PATH }, () => withBrowser(run));

/** Sends the typed code and answers it with `refusal`, then lets a status read land. */
const refuse = async ({ page, server, submit }, refusal) => {
  const before = server.code;
  await submit.click();
  await waitFor(() => server.code !== before, 'the code was never sent');
  const readsBefore = server.statusReads;
  server.code.resolve(refusal);
  await waitFor(() => server.statusReads > readsBefore, 'the status was never read');
  await page.evaluate(settle);
};

/** Starts a Steam sign-in the server answers with a general failure, while `readEnding` answers reads of its ending. */
const failSteamStart = async (browser, readEnding) => {
  const server = { attemptId: null, canceled: null };
  const opened = await openIntegrations(browser, 1440, {
    'GET /api/steam-auth/status': (route) =>
      new URL(route.request().url()).searchParams.has('attemptId')
        ? readEnding(route, server.attemptId)
        : route.fulfill({ json: FREE }),
    'POST /api/steam-auth/login': (route) => {
      server.attemptId = route.request().postDataJSON().attemptId;
      const { status, stageKey } = UNEXPECTED;
      return route.fulfill({ status, json: { error: 'failed', stageKey } });
    },
    'POST /api/steam-auth/login/cancel': (route) => {
      server.canceled = route.request().postDataJSON().attemptId;
      return route.fulfill({ json: { message: 'ok' } });
    }
  });
  const { page, dialog, button } = opened;
  await page.locator('.steam-integration .mgmt-row__actions button').first().click();
  await dialog.locator('input[type="text"]').fill('alice');
  await dialog.locator('input[type="password"]').fill('secret');
  await button(FIRST_STEP.Steam).click();
  return { ...opened, server };
};

/** Refuses the code twice, the second time being the person sending the kept code again, then cancels. */
const checkKept = async (opened, refusal, width) => {
  const { server, dialog, box, submit, back } = opened;
  const attempt = server.attemptId;
  for (const time of ['first', 'second']) {
    await refuse(opened, refusal);
    const label = `${width} px, ${time} time`;
    assert.equal(await box.count(), 1, `${label}: the code step is gone`);
    assert.equal(await box.inputValue(), 'LATE1', `${label}: the typed code is gone`);
    assert.equal(await submit.isEnabled(), true, `${label}: the code cannot be sent`);
    const reason = dialog.getByText(t(refusal.stageKey), { exact: true });
    assert.equal(await reason.isVisible(), true, `${label}: the reason is not shown`);
  }
  assert.equal(server.attemptId, attempt);
  await back.click();
  await waitFor(() => server.attemptId === null, 'the sign-in was never canceled');
};

browserTest('Steam: a failed start of a saved sign-in ends as saved', async (browser) => {
  const { context, page } = await failSteamStart(browser, (route, attemptId) =>
    route.fulfill({
      json: {
        ...FREE,
        isAuthenticated: true,
        loginEnding: {
          attemptId,
          status: 'completed',
          stageKey: 'modals.steamAuth.success.authenticatedAs'
        }
      }
    })
  );
  try {
    await waitForDialogClosed(page);
  } finally {
    await context.close();
  }
});

browserTest('Steam: a failed start nobody can read the end of is canceled', async (browser) => {
  const { context, server, dialog, button } = await failSteamStart(browser, (route) =>
    route.fulfill({ status: 500, json: {} })
  );
  try {
    await waitFor(() => server.canceled !== null, 'the sign-in was never canceled');
    assert.equal(server.canceled, server.attemptId);
    await button(FIRST_STEP.Steam).waitFor();
    assert.equal(await dialog.getByText(t(UNEXPECTED.stageKey)).isVisible(), true);
  } finally {
    await context.close();
  }
});

for (const platform of ['Steam', 'Epic']) {
  for (const place of ['integrations', 'wizard']) {
    for (const { free, ...refusal } of KEPT[platform]) {
      browserTest(
        `${platform}, ${place}: ${refusal.stageKey} leaves the open sign-in at its code step`,
        async (browser) => {
          for (const width of [1440, 390]) {
            const opened = await openCodeStep(browser, width, { platform, place, free });
            try {
              await checkKept(opened, refusal, width);
            } finally {
              await opened.context.close();
            }
          }
        }
      );
    }
  }
}

// Steam answers a code this way while anybody's sign-in runs, before it looks at whose code it is.
for (const place of ['integrations', 'wizard']) {
  browserTest(
    `Steam, ${place}: a code of a sign-in that ended, sent while somebody else signs in, goes back to the first step`,
    async (browser) => {
      const free = { ...FREE };
      const opened = await openCodeStep(browser, 1440, { place, free });
      const { context, server, dialog, box, button } = opened;
      try {
        server.attemptId = null;
        Object.assign(free, {
          canManage: false,
          canSignIn: false,
          ownershipReason: 'login-in-progress'
        });
        await refuse(opened, IN_PROGRESS);
        await button(FIRST_STEP.Steam).waitFor();
        const failure = dialog.getByRole('alert').getByText(t(IN_PROGRESS.stageKey));
        assert.equal(await failure.isVisible(), true, 'the reason is not shown');
        assert.notEqual(await box.first().inputValue(), 'LATE1', 'the code step is still open');
      } finally {
        await context.close();
      }
    }
  );
}

for (const platform of ['Steam', 'Epic']) {
  browserTest(
    `${platform}: a general failure of a sign-in that ended goes back to the first step`,
    async (browser) => {
      const opened = await openCodeStep(browser, 1440, { platform });
      const { context, server, dialog, button } = opened;
      try {
        server.attemptId = null;
        await refuse(opened, UNEXPECTED);
        await button(FIRST_STEP[platform]).waitFor();
        assert.equal(await dialog.getByText(t(UNEXPECTED.stageKey)).isVisible(), true);
      } finally {
        await context.close();
      }
    }
  );
}
