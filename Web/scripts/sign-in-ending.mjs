import assert from 'node:assert/strict';
import { heldPage, turns } from './component-hooks.mjs';
import {
  loseSteamAnswer,
  mappingSignedIn,
  mount,
  setup,
  startEndingIn,
  steamContext,
  useSteamAuthentication,
  useWaitingEpicMappingAuth,
  waitingAliases
} from './integration-sign-in.mjs';
import { compileToUrl } from './transpile-module.mjs';

/**
 * The Epic sign-in dialog that lost its code's answer and waits for the attempt's ending. Moved from
 * `test-sign-in-undecided-ending-reads-access-again.mjs`; `epicEnding` gained the time it lets pass
 * before it reads the dialog as an optional parameter.
 *
 * Below it, the Epic, Xbox and Steam dialogs whose attempt ends undecided, moved from
 * `test-sign-in-failure-gone-once-signed-in.mjs` (`useWaitingEpicMappingAuth` there was imported as
 * `useEpicMappingAuth`). Each gained `waitMs` as an optional last parameter: given, the reads work
 * again after the ending and that much time passes with nothing else happening, in place of the
 * status read the test makes by default.
 */

const EPIC_WINDOW_MS = 5 * 60 * 1000;
const FAILED_FETCH = () => new TypeError('Failed to fetch');

/** Lets the dialog's reads answer and draws it again, a few times. */
const settle = (view) => heldPage(view.render, view.unmount).settle();

/**
 * Epic: the code's answer is lost and the server saves the sign-in. On the server's ending push the dialog reads its
 * status (A) and the wait makes its final read (B), which fails. `order` is the order A and B answer in. `waitMs` is
 * the time that passes after both answers before the dialog is read, by default the attempt's whole window.
 */
const epicEnding = async (t, order, waitMs = EPIC_WINDOW_MS) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = setup();
  globalThis.hubConnected = true;
  startEndingIn(server, 'Epic', EPIC_WINDOW_MS);
  const held = [];
  let holding = false;
  server.api.getEpicMappingAuthStatus = (attemptId) => {
    if (!holding) return Promise.resolve(server.status);
    const read = Promise.withResolvers();
    held.push({ name: attemptId ? 'B' : 'A', ...read });
    return read.promise;
  };
  server.api.completeEpicMappingAuth = async () => {
    throw FAILED_FETCH();
  };
  const view = await mount(() => useWaitingEpicMappingAuth());
  try {
    await view.read().startLogin();
    await settle(view);
    view.read().actions.setAuthorizationCode('code-1');
    view.render();
    await view.read().actions.handleAuthenticate();
    await settle(view);
    assert.equal(view.render().state.awaitingEnding, true, 'Epic: the dialog waits for the ending');

    server.status = mappingSignedIn('attempt-1');
    holding = true;
    globalThis.hubEmit('IntegrationLoginEnded', { attemptId: 'attempt-1' });
    await settle(view);
    holding = false;
    for (const name of order) {
      const read = held.find((entry) => entry.name === name);
      assert.ok(read, `Epic: read ${name} was not sent on the ending push`);
      if (name === 'A') read.resolve(server.status);
      else read.reject(FAILED_FETCH());
      await settle(view);
    }
    t.mock.timers.tick(waitMs);
    await settle(view);
    const { error } = view.render().state;
    return error === null
      ? null
      : `the account is signed in on the server, but the dialog still shows "${error}"`;
  } finally {
    view.unmount();
  }
};

// Xbox on the hub whose events the test sends, as the Steam flow in `loseSteamAnswer` is.
const { useXboxMappingAuth } = await import(
  await compileToUrl('../src/hooks/useXboxMappingAuth.ts', waitingAliases)
);

/**
 * Reads that name the attempt fail while `server.attemptReadsFail` is set; a read that names none fails while
 * `server.statusReadsFail` is set, and otherwise answers.
 */
const attemptReads = (server, platform) => {
  server.api[`get${platform}MappingAuthStatus`] = async (attemptId) => {
    if (attemptId ? server.attemptReadsFail : server.statusReadsFail)
      throw new TypeError('Failed to fetch');
    return server.status;
  };
};

/**
 * Epic: the code's answer is lost, so the dialog waits for the attempt's ending. `failed`: every read that names the
 * attempt fails, and the server's ending push makes the next one final. `failed, status read fails`: the status read
 * after the ending fails too, until the later read. `still running`: the reads answer that the server still runs the
 * attempt, and the code window's deadline makes the next one final.
 */
const epic = async (t, ending, waitMs) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = setup();
  globalThis.hubConnected = true;
  startEndingIn(server, 'Epic', EPIC_WINDOW_MS);
  attemptReads(server, 'Epic');
  server.api.completeEpicMappingAuth = async (_code, _signal, attemptId) => {
    // The server saved the sign-in when the reply was lost.
    if (ending !== 'still running') server.status = mappingSignedIn(attemptId);
    throw new TypeError('Failed to fetch');
  };
  const view = await mount(() => useWaitingEpicMappingAuth());
  await view.read().startLogin();
  await turns(2);
  view.render();
  view.read().actions.setAuthorizationCode('code-1');
  view.render();
  server.attemptReadsFail = ending !== 'still running';
  server.statusReadsFail = ending === 'failed, status read fails';
  await view.read().actions.handleAuthenticate();
  await turns(2);
  view.render();
  await turns(2);
  view.render();
  if (ending !== 'still running')
    globalThis.hubEmit('IntegrationLoginEnded', { attemptId: 'attempt-1' });
  else t.mock.timers.tick(EPIC_WINDOW_MS);
  await turns(4);
  view.render();
  const endedView = view.render();
  const ended = endedView.state.error;
  const endedSignedIn = endedView.authStatus?.isAuthenticated;
  server.statusReadsFail = false;
  // The attempt the server still ran saves after the dialog's deadline.
  server.status = mappingSignedIn('attempt-1');
  if (waitMs === undefined) await view.read().refreshStatus();
  else {
    server.attemptReadsFail = false;
    t.mock.timers.tick(waitMs);
    await settle(view);
  }
  await turns(2);
  const drawn = view.render();
  view.unmount();
  return {
    ended,
    endedSignedIn,
    after: drawn.state.error,
    signedIn: drawn.authStatus?.isAuthenticated
  };
};

const XBOX_WINDOW_MS = 60 * 1000;

/**
 * Xbox: the device code is approved and saved while the page hears nothing, and the read at the code's deadline
 * fails. Xbox reads the ending only at the deadline, and a deadline read that still names the attempt keeps waiting,
 * so only the failed read ends it undecided.
 */
const xbox = async (t, waitMs) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = setup();
  globalThis.hubConnected = true;
  startEndingIn(server, 'Xbox', XBOX_WINDOW_MS);
  attemptReads(server, 'Xbox');
  const view = await mount(() => useXboxMappingAuth());
  await view.read().startLogin();
  await turns(2);
  view.render();
  server.status = mappingSignedIn('attempt-1');
  server.attemptReadsFail = true;
  t.mock.timers.tick(XBOX_WINDOW_MS);
  await turns(4);
  view.render();
  const ended = view.render().state.error;
  if (waitMs === undefined) await view.read().refreshStatus();
  else {
    server.attemptReadsFail = false;
    t.mock.timers.tick(waitMs);
    await settle(view);
  }
  await turns(2);
  const drawn = view.render();
  view.unmount();
  return { ended, after: drawn.state.error, signedIn: drawn.authStatus?.isAuthenticated };
};

const STEAM_WINDOW_MS = 60 * 1000;
// The Steam password wait ends 15 minutes after it starts (`useSteamLoginFlow.ts`).
const STEAM_ENDING_WAIT_MS = 15 * 60 * 1000;

/**
 * Steam: the password's answer is lost. `failed`: every ending read fails, and the attempt's own deadline makes the
 * last one final. `still running`: the reads answer that the server still runs the attempt until its deadline. With
 * `waitMs`, the access read the dialog makes one wait after the ending fails as well before the reads work again.
 */
const steam = async (t, ending, waitMs) => {
  const server = { saved: false };
  globalThis.steamSignIn = steamContext(server);
  const running = { attemptId: 'attempt-1' };
  const reads =
    ending === 'failed'
      ? [null, null, null]
      : [
          null,
          { ...running, loginExpiresAtUtc: new Date(Date.now() + STEAM_WINDOW_MS).toISOString() },
          running
        ];
  if (ending === 'failed') server.saved = true;
  const dialog = await loseSteamAnswer(t, reads, ({ onSuccess }) =>
    useSteamAuthentication({ onSuccess })
  );
  try {
    await turns(2);
    dialog.view.render();
    t.mock.timers.tick(ending === 'failed' ? STEAM_ENDING_WAIT_MS : STEAM_WINDOW_MS);
    await turns(4);
    const ended = dialog.view.render().state.error;
    server.saved = true;
    if (waitMs === undefined) await globalThis.steamSignIn.refreshSteamAuth();
    else {
      server.readsFail = true;
      t.mock.timers.tick(STEAM_ENDING_WAIT_MS);
      await settle(dialog.view);
      server.readsFail = false;
      t.mock.timers.tick(waitMs);
      await settle(dialog.view);
    }
    await turns(2);
    const after = dialog.view.render().state.error;
    return { ended, after, signedIn: globalThis.steamSignIn.access?.isAuthenticated };
  } finally {
    dialog.restore();
  }
};

export {
  EPIC_WINDOW_MS,
  FAILED_FETCH,
  STEAM_ENDING_WAIT_MS,
  XBOX_WINDOW_MS,
  epic,
  epicEnding,
  settle,
  steam,
  xbox
};
