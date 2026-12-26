import assert from 'node:assert/strict';
import test from 'node:test';
import { ofType } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { settle } from './sign-in-ending.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { CODE_BUTTON, openSteamSignIn } from './steam-auth-modal.mjs';

/**
 * A Steam code whose answer never reached the page. Steam refused it and still waits for a code, so the code step
 * comes back and says that no answer came. A step no code was sent from says nothing, and a reason that is already
 * there, or that Steam gave itself, stays.
 */

const ATTEMPT = 'attempt-1';
const NO_ANSWER = 'modals.steamAuth.errors.codeNoAnswer';
const REASONS = {
  twoFactor: 'modals.steamAuth.errors.codeRejected',
  email: 'modals.steamAuth.errors.emailCodeRejected'
};
const LOG_IN = 'modals.steamAuth.actions.login';
const SEND = {
  twoFactor: 'modals.steamAuth.actions.confirm',
  email: 'modals.steamAuth.actions.verify'
};

/** What the start of a sign-in answers when Steam asks for a code of `kind`, the code step's own answer too. */
const askFor = (kind) => ({
  attemptId: ATTEMPT,
  ...(kind === 'email' ? { requiresEmailCode: true } : { requiresTwoFactor: true })
});

const lost = () => {
  throw new TypeError('Failed to fetch');
};

/**
 * The dialog of Management > Integrations with a name and a password typed. `server.answer` answers the next request
 * of the sign-in, and `server.status` is what a status read says; while it is null the reads fail.
 */
const openDialog = async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = { answer: null, status: { attemptId: ATTEMPT, canCancel: true }, sent: [] };
  t.mock.method(globalThis, 'fetch', async (url, options) => {
    if (url.startsWith('/api/steam-auth/status'))
      return server.status === null ? lost() : reply(200, server.status);
    const { emailCode, twoFactorCode } = JSON.parse(options.body);
    server.sent.push(emailCode ?? twoFactorCode ?? null);
    return server.answer(options);
  });
  const { view, drawn, press, type } = await openSteamSignIn();
  t.after(view.unmount);
  return {
    server,
    press,
    logIn: async (answer) => {
      server.answer = answer;
      await press(LOG_IN);
    },
    sendCode: async (kind, code, answer) => {
      server.answer = answer;
      await type(code);
      await press(SEND[kind]);
      assert.equal(server.sent.at(-1), code, 'the code was not sent');
    },
    /** The server announces that the attempt moved on, and the page reads where it is. */
    push: async () => {
      globalThis.hubEmit('IntegrationLoginEnded', { attemptId: ATTEMPT });
      await settle(view);
    },
    /** The code step the dialog is at and the reason it gives, or null at another step. */
    codeStep: () => {
      const { needsEmailCode, needsTwoFactor } = view.render().state;
      const [strip] = ofType(drawn()[0], 'LoginAttemptStatus');
      const kind = needsEmailCode ? 'email' : needsTwoFactor ? 'twoFactor' : null;
      return kind && { kind, reason: strip.props.error };
    }
  };
};

/** The dialog at the code step of `kind`, opened by the answer to name and password. */
const atCodeStep = async (t, kind) => {
  const dialog = await openDialog(t);
  await dialog.logIn(() => reply(200, askFor(kind)));
  assert.deepEqual(dialog.codeStep(), { kind, reason: null }, 'a step that just opened');
  dialog.server.status = { attemptId: ATTEMPT, canCancel: true, pendingPrompt: kind };
  return dialog;
};

for (const kind of ['twoFactor', 'email']) {
  test(`${kind}: a code whose answer was lost brings its step back and says that no answer came`, async (t) => {
    for (const known of ['the first read', 'a later push']) {
      await t.test(`known by ${known}`, async (inner) => {
        const dialog = await atCodeStep(inner, kind);
        const refused = dialog.server.status;
        if (known === 'a later push') dialog.server.status = null;
        await dialog.sendCode(kind, 'GUARD', lost);
        if (known === 'a later push') {
          assert.equal(dialog.codeStep().reason, null, 'while nobody knows how the code did');
          dialog.server.status = refused;
          await dialog.push();
        }
        assert.deepEqual(dialog.codeStep(), { kind, reason: NO_ANSWER });
        // The next code goes out, and its own answer replaces the sentence.
        await dialog.sendCode(kind, 'AGAIN', () =>
          reply(400, { ...askFor(kind), stageKey: REASONS[kind] })
        );
        assert.deepEqual(dialog.codeStep(), { kind, reason: REASONS[kind] });
      });
    }
  });

  test(`${kind}: a reason that is already there stays when the answer to the next code is lost`, async (t) => {
    const dialog = await atCodeStep(t, kind);
    await dialog.sendCode(kind, 'WRONG', () =>
      reply(400, { ...askFor(kind), stageKey: REASONS[kind] })
    );
    assert.deepEqual(dialog.codeStep(), { kind, reason: REASONS[kind] }, 'its own reason');
    await dialog.sendCode(kind, 'AGAIN', lost);
    assert.deepEqual(dialog.codeStep(), { kind, reason: REASONS[kind] });
  });

  test(`${kind}: a code step that opens because the answer to name and password was lost says nothing`, async (t) => {
    const dialog = await openDialog(t);
    dialog.server.status = { attemptId: ATTEMPT, canCancel: true, pendingPrompt: kind };
    await dialog.logIn(lost);
    assert.deepEqual(dialog.codeStep(), { kind, reason: null });
  });
}

for (const [name, logIn] of Object.entries({
  'the phone approval': () => deferred().promise,
  'the lost answer to name and password': lost
})) {
  test(`a code box opened during ${name} says nothing until a code was sent from it`, async (t) => {
    const dialog = await openDialog(t);
    await dialog.logIn(logIn);
    await dialog.press(CODE_BUTTON);
    assert.deepEqual(dialog.codeStep(), { kind: 'twoFactor', reason: null }, 'an opened box');
    dialog.server.status = { attemptId: ATTEMPT, canCancel: true, pendingPrompt: 'twoFactor' };
    await dialog.push();
    assert.deepEqual(dialog.codeStep(), { kind: 'twoFactor', reason: null });
    assert.deepEqual(dialog.server.sent, [null], 'no code was sent');

    await dialog.sendCode('twoFactor', 'GUARD', lost);
    assert.deepEqual(dialog.codeStep(), { kind: 'twoFactor', reason: NO_ANSWER });
  });
}
