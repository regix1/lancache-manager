import assert from 'node:assert/strict';
import test from 'node:test';
import { runSetup as runSharedSetup } from './shell-script.mjs';

const secretPassword = 'secret-password-must-not-print';

const runSetup = (options) => runSharedSetup({ failReadOutput: secretPassword, ...options });

const assertUnreadableWarning = (run) => {
  assert.equal(run.status, 0, run.stderr);
  assert.match(run.stdout, /exists but could not be read/i);
  assert.match(run.stdout, /was not changed/i);
  assert.match(run.stdout, /disk.*permissions/i);
  assert.doesNotMatch(run.stdout, /is not valid JSON/i);
  assert.doesNotMatch(run.stdout, /has no readable username or password/i);
  assert.doesNotMatch(run.stdout, /setup-only/i);
  assert.doesNotMatch(run.stdout, /Open the UI/i);
  assert.doesNotMatch(run.stdout, /Delete/i);
  assert.doesNotMatch(run.stdout, /will stop/i);
  assert.equal((run.stdout + run.stderr).includes(secretPassword), false);
};

test('S1 reports an unreadable credentials file without jq and does not suggest deleting it', () => {
  const { run } = runSetup({
    fileContents: `{"username":"u","password":"${secretPassword}"}\n`,
    failRead: true,
    withJq: false
  });
  assertUnreadableWarning(run);
});

test('S2 reports an unreadable credentials file with jq and does not suggest deleting it', () => {
  const { run, jqCalled } = runSetup({
    fileContents: `{"username":"u","password":"${secretPassword}"}\n`,
    failRead: true,
    withJq: true,
    jqValidJson: true,
    jqUsername: 'u',
    jqPassword: secretPassword
  });
  assertUnreadableWarning(run);
  assert.equal(jqCalled, false);
});

test('S3 keeps the invalid JSON warning and delete guidance when jq reads broken JSON', () => {
  const { run, jqCalled } = runSetup({
    fileContents: '{not-json\n',
    failRead: false,
    withJq: true,
    jqValidJson: false
  });
  assert.equal(run.status, 0, run.stderr);
  assert.equal(jqCalled, true);
  assert.match(run.stdout, /is not valid JSON/);
  assert.match(run.stdout, /Delete the file/);
});

test('S4 keeps the incomplete credentials warning and delete guidance with and without jq', () => {
  for (const withJq of [false, true]) {
    const { run } = runSetup({
      fileContents: '{"username":"u"}\n',
      failRead: false,
      withJq,
      jqValidJson: true,
      jqUsername: 'u',
      jqPassword: ''
    });
    assert.equal(run.status, 0, run.stderr);
    assert.match(run.stdout, /has no readable username or password/);
    assert.match(run.stdout, /Delete the file/);
  }
});

test('S5 leaves user, port and database unset when an unreadable file hides them', () => {
  const { run } = runSetup({
    fileContents: `{"username":"bob","password":"${secretPassword}","port":6000,"database":"games"}\n`,
    failRead: true,
    withJq: false,
    unsetVars: ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB'],
    printVars: ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB']
  });
  assertUnreadableWarning(run);
  assert.match(run.stdout, /^ENV:POSTGRES_USER=<UNSET>$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_PORT=<UNSET>$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_DB=<UNSET>$/m);
});

test('S6 keeps operator user, port and database when the credentials file is unreadable', () => {
  const { run } = runSetup({
    fileContents: `{"username":"bob","password":"${secretPassword}","port":6000,"database":"d"}\n`,
    failRead: true,
    withJq: false,
    envOverrides: { POSTGRES_USER: 'carl', POSTGRES_PORT: '6001', POSTGRES_DB: 'games' },
    printVars: ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB']
  });
  assertUnreadableWarning(run);
  assert.match(run.stdout, /^ENV:POSTGRES_USER=carl$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_PORT=6001$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_DB=games$/m);
});

test('S7 exports user, password, port and database from a readable file without jq', () => {
  const { run } = runSetup({
    fileContents: '{"username":"bob","password":"pw","port":6000,"database":"games"}\n',
    failRead: false,
    withJq: false,
    printVars: ['POSTGRES_USER', 'POSTGRES_PASSWORD', 'POSTGRES_PORT', 'POSTGRES_DB']
  });
  assert.equal(run.status, 0, run.stderr);
  assert.match(run.stdout, /^ENV:POSTGRES_USER=bob$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_PASSWORD=pw$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_PORT=6000$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_DB=games$/m);
});

test('S8 prints no external target line when host and password are set and the file is unreadable', () => {
  const { run } = runSetup({
    fileContents: `{"username":"bob","password":"${secretPassword}","port":6000,"database":"games"}\n`,
    failRead: true,
    withJq: false,
    envOverrides: { POSTGRES_HOST: 'db.local', POSTGRES_PASSWORD: secretPassword },
    unsetVars: ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB'],
    printVars: ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB']
  });
  assertUnreadableWarning(run);
  assert.doesNotMatch(run.stdout, /External target/);
  assert.match(run.stdout, /^ENV:POSTGRES_USER=<UNSET>$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_PORT=<UNSET>$/m);
  assert.match(run.stdout, /^ENV:POSTGRES_DB=<UNSET>$/m);
});
