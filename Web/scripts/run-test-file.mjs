import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/**
 * Runs the test file `script` (a file name in this folder) in its own Node process, from `Web/`,
 * with `env` added to this process's environment, and returns its exit status and everything it
 * printed. For a test that reads another test's printed report, or runs it in another browser.
 *
 * @param {string} script
 * @param {Record<string, string>} [env]
 * @returns {{ status: number | null, output: string }}
 */
export const runTestFile = (script, env = {}) => {
  // Under `node --test` this process carries the runner's child marker, which would make the child
  // report in the runner's binary protocol instead of printing its report.
  const inherited = { ...process.env };
  delete inherited.NODE_TEST_CONTEXT;
  const run = spawnSync(process.execPath, [fileURLToPath(new URL(script, import.meta.url))], {
    cwd: fileURLToPath(new URL('..', import.meta.url)),
    env: { ...inherited, ...env },
    encoding: 'utf8',
    maxBuffer: 256 * 1024 * 1024
  });
  return { status: run.status, output: `${run.stdout}${run.stderr}` };
};
