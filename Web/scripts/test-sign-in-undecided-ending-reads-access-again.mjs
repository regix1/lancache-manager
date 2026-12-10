import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import {
  loseSteamAnswer,
  mount,
  setup,
  steamContext,
  useSteamAuthentication
} from './integration-sign-in.mjs';
import { FAILED_FETCH, STEAM_ENDING_WAIT_MS, epicEnding, settle } from './sign-in-ending.mjs';
import {
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A sign-in dialog lost the answer to its sign-in, waited for the attempt's ending, and its last ending read failed,
 * so the dialog ends the attempt undecided ("the sign-in attempt expired"). The server's own view of the sign-in has
 * moved on meanwhile: the account was saved, or the attempt ended and the sign-in is free again. The dialog must read
 * that view again by itself, before or once the attempt's window is over, so it does not stay on "expired" while
 * signed in, or keep its sign-in buttons disabled by the access it read while the attempt still ran. Nothing else
 * happens in these cases: no reload, no reconnect, no other push.
 *
 * Every wait for a lost sign-in's ending (`useSignInEndingWait`) is checked. Epic reads its status on the server's
 * ending push at the same time as the wait's final read, so both orders of those two answers are run.
 */

/** The Steam access the provider read while the attempt still ran: the sign-in is taken by that attempt. */
const steamRunning = {
  canManage: true,
  canSignIn: false,
  canCancel: true,
  attemptId: 'attempt-1',
  loginInProgress: true
};

/**
 * What the person sees of the Steam dialog once the wait's deadline made the last ending read, which failed, and
 * another window has passed after it.
 */
const steamButtons = async (t, view) => {
  t.mock.timers.tick(STEAM_ENDING_WAIT_MS);
  await settle(view);
  if (view.render().state.error === null)
    return 'the undecided ending showed no failure, so this case cannot see it';
  t.mock.timers.tick(STEAM_ENDING_WAIT_MS);
  await settle(view);
  return view.render().state.canAuthenticate === true
    ? null
    : 'the attempt is over and the server offers the sign-in again, but the sign-in buttons stay disabled';
};

/** Steam: the password's answer is lost and every ending read fails; the attempt ends unsaved on the server. */
const steamEnding = async (t) => {
  globalThis.steamSignIn = steamContext({ saved: false });
  const dialog = await loseSteamAnswer(t, [null, null, null], ({ onSuccess }) =>
    useSteamAuthentication({ onSuccess })
  );
  try {
    await settle(dialog.view);
    Object.assign(globalThis.steamSignIn, { access: { ...steamRunning } });
    await settle(dialog.view);
    return await steamButtons(t, dialog.view);
  } finally {
    dialog.restore();
  }
};

/**
 * Steam's phone wait: the dialog waits for the phone approval, the person switches to typing the code, and the
 * approval's ending reads fail; the attempt ends unsaved on the server.
 */
const steamPhoneEnding = async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  setup();
  globalThis.hubConnected = true;
  globalThis.steamSignIn = steamContext({ saved: false });
  const originalFetch = globalThis.fetch;
  // Every ending read fails; the sign-in request itself waits on the phone and never answers.
  globalThis.fetch = async (url) => {
    if (url.startsWith('/api/steam-auth/status')) throw FAILED_FETCH();
    return new Promise(() => undefined);
  };
  const view = await mount(() => useSteamAuthentication());
  try {
    view.read().actions.setUsername('steam');
    view.read().actions.setPassword('password');
    view.render();
    void view.read().actions.handleAuthenticate();
    await settle(view);
    assert.equal(
      view.render().state.waitingForMobileConfirmation,
      true,
      'Steam: waits on the phone'
    );
    view.read().actions.switchToManualCode();
    await settle(view);
    Object.assign(globalThis.steamSignIn, { access: { ...steamRunning } });
    await settle(view);
    return await steamButtons(t, view);
  } finally {
    view.unmount();
    globalThis.fetch = originalFetch;
  }
};

/** Each wait the rule covers, by its file and the wait state it is handed, with its cases. */
const drivers = {
  'Web/src/hooks/useEpicMappingAuth.ts endingWait': ordersOf(['A', 'B']).map((order) => [
    `read A (status on the push) and read B (final ending read) answer in the order ${order.join(', ')}`,
    (t) => epicEnding(t, order)
  ]),
  'Web/src/hooks/useSteamLoginFlow.ts endingWait': [['every ending read fails', steamEnding]],
  'Web/src/hooks/useSteamLoginFlow.ts phoneWait': [
    ['the code box was opened beside the phone wait and every ending read fails', steamPhoneEnding]
  ]
};

/** Every wait for a lost sign-in's ending in the shipped hooks: the members of this rule. */
const endingWaits = () =>
  sourceFiles()
    .map(({ file, text }) => ({ shown: normalizePath(path.relative(repository, file)), text }))
    .filter(({ shown }) => shown.startsWith('Web/src/'))
    .flatMap(({ shown, text }) =>
      collectNodes(
        parseSource(shown, text),
        (node) =>
          ts.isCallExpression(node) &&
          ts.isIdentifier(node.expression) &&
          node.expression.text === 'useSignInEndingWait'
      ).map((call) => `${shown} ${call.arguments[0].getText()}`)
    );

test('a sign-in whose ending stayed undecided reads the access again and shows what the server holds', async (t) => {
  const members = endingWaits();
  assert.ok(members.length > 0, 'no hook waits for a lost sign-in ending');
  assert.deepEqual(
    members.filter((member) => !(member in drivers)),
    [],
    'a hook waits for a lost sign-in ending and has no case here'
  );
  const wrong = [];
  for (const member of members) {
    for (const [name, run] of drivers[member]) {
      const result = await quietConsole(() => run(t));
      t.mock.timers.reset();
      if (result !== null) wrong.push(`${member}, ${name}: ${result}`);
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
