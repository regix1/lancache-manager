import assert from 'node:assert/strict';
import test from 'node:test';
import { runSetup } from './shell-script.mjs';

const exportedVars = ['POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_DB'];

for (const withJq of [false, true]) {
  test(`a credentials file in a folder that refuses root is reported as unreadable, ${withJq ? 'with' : 'without'} jq`, () => {
    const options = { withJq, unsetVars: exportedVars, printVars: exportedVars };

    const { run: newInstall } = runSetup(options);
    assert.equal(newInstall.status, 0, newInstall.stderr);
    assert.match(newInstall.stdout, /setup-only mode/, 'a new install must still ask');
    assert.doesNotMatch(newInstall.stdout, /could not be read/);
    assert.match(newInstall.stdout, /^ENV:POSTGRES_USER=lancache$/m);

    const { run: refused } = runSetup({ ...options, refuseFolder: true });
    assert.equal(refused.status, 0, refused.stderr);
    assert.match(
      refused.stdout,
      /could not be read/,
      'the start log does not say that the saved credentials could not be read'
    );
    assert.match(refused.stdout, /was not changed/);
    assert.doesNotMatch(refused.stdout, /setup-only|Open the UI|Delete/);
    for (const name of exportedVars) {
      assert.match(
        refused.stdout,
        new RegExp(`^ENV:${name}=<UNSET>$`, 'm'),
        `a default ${name} was exported over the value in the saved file`
      );
    }
  });
}
