import assert from 'node:assert/strict';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

const exportedVars = ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB', 'POSTGRES_HOST'];

const parseExported = (stdout) => {
  const values = new Map();
  for (const line of stdout.split(/\r?\n/)) {
    const match = /^ENV:([A-Z_]+)=(.*)$/.exec(line);
    if (match) {
      values.set(match[1], match[2]);
    }
  }
  return values;
};

test('unreadable credentials file leaves unset user, port, and database unset and keeps operator values', () => {
  const fileContents =
    '{"username":"file_user","password":"file_password","host":"db.internal","port":6432,"database":"file_db"}\n';

  const unsetRun = runSetup({
    fileContents,
    failRead: true,
    unsetVars: [
      'POSTGRES_USER',
      'POSTGRES_PORT',
      'POSTGRES_DB',
      'POSTGRES_HOST',
      'POSTGRES_PASSWORD'
    ],
    printVars: exportedVars
  });
  assert.equal(unsetRun.run.status, 0, unsetRun.run.stderr);
  const unsetValues = parseExported(unsetRun.run.stdout);
  for (const name of ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB', 'POSTGRES_HOST']) {
    assert.equal(
      unsetValues.get(name),
      '<UNSET>',
      `expected ${name} to stay unset after an unreadable credentials file, got ${unsetValues.get(name)}`
    );
  }

  const operatorRun = runSetup({
    fileContents,
    failRead: true,
    envOverrides: {
      POSTGRES_USER: 'ops_user',
      POSTGRES_PORT: '7432',
      POSTGRES_DB: 'ops_db'
    },
    printVars: exportedVars
  });
  assert.equal(operatorRun.run.status, 0, operatorRun.run.stderr);
  const operatorValues = parseExported(operatorRun.run.stdout);
  assert.equal(operatorValues.get('POSTGRES_USER'), 'ops_user');
  assert.equal(operatorValues.get('POSTGRES_PORT'), '7432');
  assert.equal(operatorValues.get('POSTGRES_DB'), 'ops_db');
  assert.equal(operatorValues.get('POSTGRES_HOST'), '<UNSET>');
});
