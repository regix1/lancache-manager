import { deferred } from './login-hook-drivers.mjs';
import { answers, expandAll, openTab, waitFor } from './tab-page.mjs';
import { server as builtApp, settle, translator } from './transpile-module.mjs';

/**
 * The manager's own sign-ins in the built app, on Management > Integrations and in the setup wizard, over a server
 * whose answers a test holds.
 */

const t = translator('en');
const DIALOG = '[role="dialog"]';

/** The status answer of a platform nobody is signed in to and no sign-in runs for. */
const FREE = {
  mode: 'anonymous',
  isAuthenticated: false,
  canManage: true,
  canSignIn: true,
  canCancel: false,
  canLogout: false,
  canRecover: false
};

/** The status answer while somebody else signs in to the platform. */
const HELD = { ...FREE, canSignIn: false, ownershipReason: 'login-in-progress' };

/** The status answer of a platform whose saved login has no known owner, which this caller may take over. */
const RECOVERABLE = {
  ...FREE,
  canManage: false,
  canSignIn: false,
  canRecover: true,
  ownershipReason: 'reauthentication-required'
};

/** The status answer once the caller's sign-in is saved. */
const SAVED = {
  ...FREE,
  mode: 'authenticated',
  isAuthenticated: true,
  canLogout: true,
  username: 'alice',
  displayName: 'alice'
};

/** The status answer of a Steam Web API that works without a key. */
const KEY_STATUS = {
  version: 'V2',
  isV2Available: true,
  isV1Available: false,
  hasApiKey: false,
  isFullyOperational: true,
  message: '',
  lastChecked: '2026-12-11T18:05:16Z',
  canManage: true
};

/** Answers a status read with `FREE` or the failure `status`, once `read` is let go. */
const heldStatus =
  (read, ending, status = 500) =>
  async (route) => {
    await read.promise;
    return ending === 'answers'
      ? route.fulfill({ json: FREE })
      : route.fulfill({ status, json: {} });
  };

/** `own` maps `"<METHOD> <path>"` to a route handler and is asked first; `stub` answers the rest. */
const openPage = async (browser, { width, own, stub = answers(), ...options }) => {
  const rest = builtApp(stub);
  const tab = await openTab(browser, {
    width,
    language: 'en',
    route: (route) => {
      const request = route.request();
      const handle = own[`${request.method()} ${new URL(request.url()).pathname}`];
      return handle ? handle(route) : rest(route);
    },
    ...options
  });
  // The wizard is a dialog itself, and a sign-in's own dialog opens after it.
  const dialog = tab.page.locator(DIALOG).last();
  return {
    ...tab,
    dialog,
    button: (key) => tab.page.getByRole('button', { name: t(key), exact: true })
  };
};

/** Opens Integrations with every card expanded. */
const openIntegrations = async (browser, width, own) => {
  const page = await openPage(browser, {
    width,
    own,
    stored: { 'management-active-section': 'integrations' },
    tab: 'management',
    shown: 'main div[role="button"][aria-expanded]'
  });
  await expandAll(page.page);
  return page;
};

/** Opens the setup wizard at `step`, once `shown` is on the page. */
const openWizard = (browser, width, own, step, shown) => {
  const stub = answers();
  stub['/api/system/setup'] = {
    ...stub['/api/system/setup'],
    isCompleted: false,
    hasProcessedLogs: false,
    currentSetupStep: step
  };
  return openPage(browser, { width, own, stub, tab: 'dashboard', shown });
};

/**
 * How each platform's sign-in is reached in each place: its requests and the buttons at its code step. `open` starts it
 * from the page, `start` starts another one from the dialog's first step, and `codeStep` waits for the code step and
 * returns its box. Xbox has no box and no button to send: its code is typed at Microsoft.
 */
const PLATFORMS = {
  Steam: {
    status: '/api/steam-auth/status',
    // The first request starts the attempt; a later one with a code sends it.
    posts: ['/api/steam-auth/login'],
    cancel: 'POST /api/steam-auth/login/cancel',
    started: { requiresEmailCode: true },
    // How a status read names the ending of an attempt it is asked about, once that one is saved.
    savedKey: 'modals.steamAuth.success.authenticatedAs',
    wizard: ['steam-auth', 'input[name="steam-auth-mode"]'],
    buttons: () => ['modals.steamAuth.actions.verify', 'common.cancel'],
    async open({ page, dialog, button }, place) {
      if (place === 'wizard') {
        await page.locator('input[name="steam-auth-mode"][value="account"]').check({ force: true });
      } else {
        const opener = page.locator('.steam-integration .mgmt-row__actions button').first();
        await opener.scrollIntoViewIfNeeded();
        await opener.click();
      }
      await dialog.locator('input[type="text"]').fill('alice');
      await this.start({ dialog, button });
    },
    async start({ dialog, button }) {
      await dialog.locator('input[type="password"]').fill('secret');
      await button('modals.steamAuth.actions.login').click();
    },
    async codeStep({ dialog }) {
      await dialog.getByText(t('modals.steamAuth.emailVerification.title')).waitFor();
      return dialog.locator('input');
    }
  },
  Epic: {
    status: '/api/epic/game-mappings/auth-status',
    posts: ['/api/epic/game-mappings/auth/login', '/api/epic/game-mappings/auth/complete'],
    cancel: 'DELETE /api/epic/game-mappings/schedule/refresh',
    started: { authorizationUrl: 'https://epic.example/auth' },
    wizard: ['epic-auth', `button:has-text("${t('initialization.epicAuth.connectButton')}")`],
    buttons: (place) =>
      place === 'wizard'
        ? ['initialization.epicAuth.submitCode', 'initialization.epicAuth.back']
        : ['modals.epicAuth.actions.submitCode', 'common.cancel'],
    async open({ button }, place) {
      const opener = button(
        place === 'wizard'
          ? 'initialization.epicAuth.connectButton'
          : 'management.sections.integrations.epicDaemonStatus.loginButton'
      );
      await opener.scrollIntoViewIfNeeded();
      await opener.click();
    },
    start: ({ button }) => button('modals.epicAuth.actions.continue').click(),
    codeStep: async ({ page, dialog }, place) =>
      place === 'wizard' ? page.locator('input[type="password"]') : dialog.locator('input')
  },
  Xbox: {
    status: '/api/xbox/game-mappings/auth-status',
    posts: ['/api/xbox/game-mappings/auth/login'],
    cancel: 'POST /api/xbox/game-mappings/auth/cancel',
    started: { userCode: 'ABCD-EFGH', verificationUri: 'https://microsoft.example/link' },
    wizard: ['xbox-auth', `button:has-text("${t('initialization.xboxAuth.connectButton')}")`],
    buttons: (place) => [
      null,
      place === 'wizard' ? 'initialization.xboxAuth.back' : 'common.cancel'
    ],
    async open({ button }, place) {
      const opener = button(
        place === 'wizard'
          ? 'initialization.xboxAuth.connectButton'
          : 'management.sections.integrations.xboxDaemonStatus.loginButton'
      );
      await opener.scrollIntoViewIfNeeded();
      await opener.click();
    },
    async codeStep({ page }) {
      await page.getByText('ABCD-EFGH').waitFor();
      return null;
    }
  }
};

/** The answer to a code the platform did not take. */
const REFUSED = { status: 400, stageKey: 'prefill.auth.signInRefused' };

/**
 * Opens the sign-in of `platform` in `place` at its code step, with a code typed and the status read that names the
 * attempt on the page. `free` is the status while no attempt runs. A sent code waits on `server.code`, which is
 * resolved with `'refused'`, `'saved'`, `'lost'` for an answer that never arrives, or a refusal's own
 * `{ status, stageKey }`. Once `server.holdReads` is set each status read waits in `server.reads`, `asksEnding` telling
 * the ones that ask how one attempt ended, and a start waits on `server.start` when that is set. `server.mapping` is the
 * time after a saved Epic sign-in in which the server still maps its games. `sendCode` sends the typed code and waits
 * until it is at the server. `startAgain` starts another attempt from the dialog's first step and leaves it at its code
 * step.
 */
const openCodeStep = async (
  browser,
  width,
  { platform = 'Steam', place = 'integrations', free = FREE } = {}
) => {
  const { status, posts, cancel, started, savedKey, wizard, buttons } = PLATFORMS[platform];
  const server = {
    attemptId: null,
    saved: false,
    mapping: false,
    holdReads: false,
    reads: [],
    start: null,
    code: null,
    // The attempt that ran at each cancel the page sent.
    cancels: [],
    statusReads: 0
  };
  const statusNow = () => {
    if (server.saved)
      return server.mapping
        ? { ...SAVED, canSignIn: false, ownershipReason: 'login-in-progress' }
        : SAVED;
    return server.attemptId === null
      ? free
      : {
          ...free,
          canSignIn: false,
          canRecover: false,
          canCancel: true,
          attemptId: server.attemptId,
          ownershipReason: 'login-in-progress'
        };
  };
  const signIn = async (route) => {
    const { attemptId, emailCode, authorizationCode } = route.request().postDataJSON();
    if (!emailCode && !authorizationCode) {
      if (server.start) await server.start.promise;
      server.attemptId = attemptId;
      const expiresAtUtc = new Date(Date.now() + 5 * 60 * 1000).toISOString();
      return route.fulfill({ json: { ...started, attemptId, expiresAtUtc } });
    }
    server.code = deferred();
    const answer = await server.code.promise;
    if (answer === 'saved') return route.fulfill({ json: { success: true } });
    if (answer === 'lost') return route.abort();
    const { status: refusedWith, stageKey } = answer === 'refused' ? REFUSED : answer;
    return route.fulfill({ status: refusedWith, json: { error: 'refused', stageKey } });
  };
  const own = {
    [`GET ${status}`]: async (route) => {
      const asked = new URL(route.request().url()).searchParams.get('attemptId');
      if (server.holdReads) {
        const read = { ...deferred(), asksEnding: asked !== null };
        server.reads.push(read);
        await read.promise;
      }
      const loginEnding =
        savedKey && asked !== null && server.saved
          ? { attemptId: asked, status: 'completed', stageKey: savedKey }
          : undefined;
      await route.fulfill({ json: { ...statusNow(), loginEnding } });
      server.statusReads += 1;
    },
    [cancel]: (route) => {
      server.cancels.push(server.attemptId);
      server.attemptId = null;
      return route.fulfill({ json: { message: 'ok' } });
    }
  };
  for (const path of posts) own[`POST ${path}`] = signIn;
  const page =
    place === 'wizard'
      ? await openWizard(browser, width, own, ...wizard)
      : await openIntegrations(browser, width, own);
  const readsBefore = server.statusReads;
  await PLATFORMS[platform].open(page, place);
  const box = await PLATFORMS[platform].codeStep(page, place);
  await waitFor(() => server.statusReads > readsBefore, 'the attempt was never read');
  await box?.fill('LATE1');
  await page.page.evaluate(settle);
  const [submit, back] = buttons(place).map((key) => key && page.button(key));
  const sendCode = async () => {
    const before = server.code;
    await submit.click();
    await waitFor(() => server.code !== before, 'the code was never sent');
  };
  const startAgain = async () => {
    await PLATFORMS[platform].start(page);
    await (await PLATFORMS[platform].codeStep(page, place)).fill('LATE2');
  };
  return { ...page, server, box, submit, back, sendCode, startAgain };
};

/** Whether `page` says anywhere that a sign-in is already in progress. */
const saysRunning = (page) =>
  page.evaluate(
    (running) => globalThis.document.body.textContent.includes(running),
    t('errors.integration.loginInProgress')
  );

export {
  DIALOG,
  FREE,
  HELD,
  heldStatus,
  KEY_STATUS,
  openCodeStep,
  openIntegrations,
  openWizard,
  PLATFORMS,
  RECOVERABLE,
  SAVED,
  saysRunning
};
