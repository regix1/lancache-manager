import assert from 'node:assert/strict';
import test from 'node:test';
import { NEEDS_SIGN_IN, hubServer, leavePage, mountPage, sessionNamed } from './prefill-page.mjs';

/**
 * A service without accounts starts every prefill session as signed in, so "signed in" says nothing
 * about whether the session is new. The Activity Log of such a service says a new session was
 * created and has no line about a login, on a start and when the page opens on a running session. A
 * service with accounts keeps its lines.
 */

const LOGIN_LINES = [
  'prefill.log.alreadyLoggedIn',
  'prefill.log.loginBeforePrefill',
  'prefill.log.loginPrompt'
];

/** The Activity Log keys after a session with `authState` was started or, when `running`, joined. */
const linesOf = async (service, authState, running) => {
  const held = { ...sessionNamed('session-1', 'Active'), authState };
  const server = hubServer({ listed: running ? [held] : [] });
  server.created = held;
  const page = await mountPage(server, service);
  try {
    if (!running) {
      await page.shown.createSession(() => undefined);
      await page.settle();
    }
    assert.equal(page.shown.session?.id, 'session-1', `${service}: the page holds no session`);
    return page.activityLog.map((line) => line.message);
  } finally {
    leavePage(page);
  }
};

test('a service without a login logs a new session as created and never names a login', async () => {
  const services = Object.keys(NEEDS_SIGN_IN).filter((service) => !NEEDS_SIGN_IN[service]);
  assert.ok(services.length > 0, 'the service table names no service without a login');

  const wrong = [];
  for (const service of services) {
    const started = await linesOf(service, 'Authenticated', false);
    if (!started.includes('prefill.log.sessionCreated'))
      wrong.push(`${service} start: no "session created" line`);
    if (started.includes('prefill.log.connectedExistingSession'))
      wrong.push(`${service} start: "connected to existing session"`);
    const joined = await linesOf(service, 'Authenticated', true);
    for (const line of LOGIN_LINES) {
      if (started.includes(line)) wrong.push(`${service} start: ${line}`);
      if (joined.includes(line)) wrong.push(`${service} opened again: ${line}`);
    }
  }
  assert.deepEqual(wrong, [], 'the Activity Log says something untrue about the session');

  for (const service of Object.keys(NEEDS_SIGN_IN).filter((id) => NEEDS_SIGN_IN[id])) {
    const created = await linesOf(service, 'NotAuthenticated', false);
    assert.ok(created.includes('prefill.log.sessionCreated'), `${service}: no created line`);
    assert.ok(created.includes('prefill.log.loginBeforePrefill'), `${service}: no login line`);
    const signedIn = await linesOf(service, 'Authenticated', true);
    assert.ok(signedIn.includes('prefill.log.alreadyLoggedIn'), `${service}: no signed-in line`);
  }
});
