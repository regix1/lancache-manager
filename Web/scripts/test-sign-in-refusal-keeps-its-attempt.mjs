import assert from 'node:assert/strict';
import {
  FREE,
  openCodeStep,
  openIntegrations,
  openWizard,
  PLATFORMS,
  RECOVERABLE
} from './integration-sign-in-page.mjs';
import { waitFor, waitForDialogClosed } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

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

/** The start of "Expires in 4m 59s", which stands beside a sign-in that waits for its code. */
const TIME_LEFT = t('prefill.persistent.loginTimeRemaining', { time: '' }).trim();

/** What the server tells this caller while somebody else signs in. */
const OTHERS_SIGN_IN = {
  ...FREE,
  canManage: false,
  canSignIn: false,
  ownershipReason: 'login-in-progress'
};

/** Sends the typed code and answers it with `refusal`, then lets a status read land. */
const refuse = async ({ page, server, sendCode }, refusal) => {
  await sendCode();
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
const checkKept = async (opened, refusal, width, place) => {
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
    if (place === 'integrations')
      assert.equal(await dialog.getByText(TIME_LEFT).isVisible(), true, `${label}: no time left`);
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
              await checkKept(opened, refusal, width, place);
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
      const { context, server, dialog, box } = opened;
      try {
        server.attemptId = null;
        Object.assign(free, OTHERS_SIGN_IN);
        await refuse(opened, IN_PROGRESS);
        // Nobody can start while the other sign-in runs, so the first step's button is Retry.
        await dialog.getByRole('button', { name: t('common.retry'), exact: true }).waitFor();
        const failure = dialog.getByRole('alert').getByText(t(IN_PROGRESS.stageKey));
        assert.equal(await failure.isVisible(), true, 'the reason is not shown');
        assert.equal(await dialog.getByText(t(IN_PROGRESS.stageKey)).count(), 1, 'said twice');
        assert.notEqual(await box.first().inputValue(), 'LATE1', 'the code step is still open');
      } finally {
        await context.close();
      }
    }
  );
}

/**
 * Opens `platform`'s sign-in in `place`, where the server refuses every start with `refusal`. `read` gives the page the
 * status `next` and returns how often `dialog`, which in the wizard is the wizard itself, then says that somebody else
 * signs in, and its height.
 */
const openRefused = async (browser, width, { platform, place, status = FREE, refusal }) => {
  const { status: path, posts, wizard } = PLATFORMS[platform];
  const server = { status, reads: 0 };
  const own = {
    [`GET ${path}`]: async (route) => {
      await route.fulfill({ json: server.status });
      server.reads += 1;
    },
    [`POST ${posts[0]}`]: (route) =>
      route.fulfill({
        status: refusal.status,
        json: { error: 'refused', stageKey: refusal.stageKey }
      })
  };
  const opened =
    place === 'wizard'
      ? await openWizard(browser, width, own, ...wizard)
      : await openIntegrations(browser, width, own);
  const { page, hub, dialog } = opened;
  const drawn = async () => {
    await page.evaluate(settle);
    return {
      reasons: await dialog.getByText(t(IN_PROGRESS.stageKey)).count(),
      height: await dialog.evaluate((box) => box.offsetHeight)
    };
  };
  const read = async (next) => {
    const before = server.reads;
    server.status = next;
    // Xbox has its status read on its own push, the other two on the shared one.
    if (platform === 'Xbox') hub.send('XboxMappingAuthStateChanged', { status: 'failed' });
    else hub.send('IntegrationLoginEnded', { attemptId: 'somebody-else' });
    await waitFor(() => server.reads > before, 'the status was never read');
    return drawn();
  };
  const start = async () => {
    await PLATFORMS[platform].open(opened, place);
    await dialog.getByText(t(refusal.stageKey)).first().waitFor();
    return drawn();
  };
  return { ...opened, drawn, read, start };
};

for (const [platform, place] of [
  ['Steam', 'integrations'],
  ['Steam', 'wizard'],
  ['Epic', 'integrations'],
  ['Epic', 'wizard'],
  ['Xbox', 'integrations'],
  ['Xbox', 'wizard']
]) {
  browserTest(
    `${platform}, ${place}: a start refused because somebody else signs in gives that reason once, in one height, while that lasts`,
    async (browser) => {
      for (const width of [1440, 390]) {
        const { context, start, read } = await openRefused(browser, width, {
          platform,
          place,
          refusal: IN_PROGRESS
        });
        try {
          const refused = await start();
          assert.equal(refused.reasons, 1, `${width} px: after the refusal`);
          // The other sign-in reaches the page's status, and later ends.
          assert.deepEqual(await read(OTHERS_SIGN_IN), refused, `${width} px: it runs`);
          assert.equal((await read(FREE)).reasons, 0, `${width} px: it ended`);
        } finally {
          await context.close();
        }
      }
    }
  );
}

for (const platform of ['Epic', 'Xbox']) {
  browserTest(
    `${platform}, wizard: somebody else's sign-in is named once beside no failure and beside another one`,
    async (browser) => {
      const refusal = { status: 429, stageKey: 'errors.rateLimit.tooManyRequests' };
      for (const width of [1440, 390]) {
        const { context, dialog, button, drawn, start, read } = await openRefused(browser, width, {
          platform,
          place: 'wizard',
          status: OTHERS_SIGN_IN,
          refusal
        });
        try {
          assert.equal((await drawn()).reasons, 1, `${width} px: no failure`);
          assert.equal(await button('common.retry').count(), 1, `${width} px: no way to ask again`);
          assert.equal((await read(FREE)).reasons, 0, `${width} px: nobody signs in`);
          assert.equal((await start()).reasons, 0, `${width} px: another failure`);
          assert.equal((await read(OTHERS_SIGN_IN)).reasons, 1, `${width} px: both`);
          const failure = dialog.getByRole('alert').getByText(t(refusal.stageKey));
          assert.equal(await failure.count(), 1, `${width} px: the failure is gone`);
        } finally {
          await context.close();
        }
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
