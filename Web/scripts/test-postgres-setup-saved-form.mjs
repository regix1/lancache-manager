import assert from 'node:assert/strict';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

// What the external database form saved: a working sign-in in which no value is the template's.
const saved = {
  username: 'appuser',
  password: 'form-password',
  host: 'db.lan',
  port: 5433,
  database: 'appdb'
};

// docker-compose.yml always sets the user; the Unraid template also sets the port and the database name.
const template = { POSTGRES_USER: 'lancache', POSTGRES_PORT: '5432', POSTGRES_DB: 'lancache' };

const starts = [
  {
    name: 'an Unraid container that keeps its template values',
    env: template,
    expected: 'appuser@db.lan:5433/appdb'
  },
  {
    name: 'a compose container, which sets only the user',
    env: { POSTGRES_USER: 'lancache' },
    expected: 'appuser@db.lan:5433/appdb'
  },
  { name: 'a container that sets none of them', env: {}, expected: 'appuser@db.lan:5433/appdb' },
  {
    name: "an operator's own user",
    env: { ...template, POSTGRES_USER: 'carl' },
    expected: 'carl@db.lan:5433/appdb'
  },
  {
    name: "an operator's own port",
    env: { ...template, POSTGRES_PORT: '6001' },
    expected: 'appuser@db.lan:6001/appdb'
  },
  {
    name: "an operator's own database",
    env: { ...template, POSTGRES_DB: 'games' },
    expected: 'appuser@db.lan:5433/games'
  },
  {
    name: "an operator's own password, which belongs to the user beside it",
    env: { ...template, POSTGRES_PASSWORD: 'operator-password' },
    expected: 'lancache@db.lan:5432/lancache'
  }
];

for (const withJq of [false, true]) {
  test(`a start after the external database form signs in with what was typed there, ${withJq ? 'with' : 'without'} jq`, () => {
    const wrong = [];
    for (const { name, env, expected } of starts) {
      const { run } = runSetup({
        fileContents: `${JSON.stringify(saved, null, 2)}\n`,
        withJq,
        jqUsername: saved.username,
        jqPassword: saved.password,
        jqHost: saved.host,
        jqPort: String(saved.port),
        jqDatabase: saved.database,
        envOverrides: env,
        printVars: [
          'POSTGRES_USER',
          'POSTGRES_HOST',
          'POSTGRES_PORT',
          'POSTGRES_DB',
          'POSTGRES_PASSWORD'
        ]
      });
      assert.equal(run.status, 0, run.stderr);
      const exported = Object.fromEntries(
        [...run.stdout.matchAll(/^ENV:POSTGRES_([A-Z]+)=(.*?)\r?$/gm)].map((match) => [
          match[1],
          match[2]
        ])
      );
      assert.equal(exported.PASSWORD, env.POSTGRES_PASSWORD ?? saved.password, name);
      const target = `${exported.USER}@${exported.HOST}:${exported.PORT}/${exported.DB}`;
      if (target !== expected) {
        wrong.push(`${name}: the app is sent to ${target} instead of ${expected}`);
      }
    }
    assert.deepEqual(wrong, []);
  });
}
