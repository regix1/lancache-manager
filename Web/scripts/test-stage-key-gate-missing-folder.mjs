import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

/**
 * The stage-key gate checks every signalr.* key the Rust processor, the API and the web app send.
 * On a full checkout where one of those folders is missing (renamed by a developer), the gate must
 * fail and say so; passing would mean it checked fewer files without a word. The shipped gate runs
 * from a copy of the repo layout whose API folder was renamed; every other folder links to the real
 * one.
 */

const WEB = fileURLToPath(new URL('..', import.meta.url));
const REPO = join(WEB, '..');

test('the stage-key gate fails on a full checkout whose API folder is missing', (t) => {
  const root = mkdtempSync(join(tmpdir(), 'stage-key-gate-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(join(root, '.git'));
  mkdirSync(join(root, 'Api', 'LancacheManagerRenamed'), { recursive: true });
  mkdirSync(join(root, 'rust-processor'));
  mkdirSync(join(root, 'Web', 'scripts'), { recursive: true });
  for (const file of ['Dockerfile', 'lancache-manager.sln'])
    copyFileSync(join(REPO, file), join(root, file));
  copyFileSync(
    join(WEB, 'scripts', 'validate-stage-keys.mjs'),
    join(root, 'Web', 'scripts', 'validate-stage-keys.mjs')
  );
  copyFileSync(join(WEB, 'package.json'), join(root, 'Web', 'package.json'));
  symlinkSync(join(WEB, 'src'), join(root, 'Web', 'src'), 'junction');
  symlinkSync(join(WEB, 'node_modules'), join(root, 'Web', 'node_modules'), 'junction');
  symlinkSync(join(REPO, 'rust-processor', 'src'), join(root, 'rust-processor', 'src'), 'junction');

  const run = spawnSync(
    process.execPath,
    [join(root, 'Web', 'scripts', 'validate-stage-keys.mjs')],
    {
      cwd: join(root, 'Web'),
      encoding: 'utf8'
    }
  );

  assert.notEqual(
    run.status,
    0,
    `the stage-key gate passed with Api/LancacheManager missing, so it skipped the API's keys without a word:\n${run.stdout.slice(0, 400)}`
  );
});
