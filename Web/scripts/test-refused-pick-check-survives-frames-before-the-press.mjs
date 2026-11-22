import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import test from 'node:test';

/**
 * The browser check of a refused services pick on Management > Clients
 * (`test-game-picker-chip-and-refused-pick-in-view.mjs`) must pass on a busy machine as it does on
 * an idle one. A click scrolls its target into view and then presses it; on an idle machine the
 * press lands in the same frame as the scroll, while on a busy one the page draws frames in between
 * and does whatever a scroll makes it do (a menu whose trigger left the screen closes). The check
 * runs here twice in its own process: once as it is, and once with every click's scroll done first
 * as a trial and the page settled before the press. Both runs must pass. Needs `npm run build` and
 * PLAYWRIGHT_PATH, as the check itself does.
 */

const WEB = fileURLToPath(new URL('..', import.meta.url));
const CHECK = join('scripts', 'test-game-picker-chip-and-refused-pick-in-view.mjs');

/**
 * A playwright-core stand-in whose `chromium` launches the real browser and makes every locator
 * click run its scroll and checks as a trial, wait for the page to settle, and only then press.
 */
const framesBeforePress = (playwrightPath) => `
const real = await import(${JSON.stringify(pathToFileURL(playwrightPath).href)});
const { settle } = await import(
  ${JSON.stringify(pathToFileURL(join(WEB, 'scripts', 'transpile-module.mjs')).href)}
);

const pressAfterFrames = async (browser) => {
  const context = await browser.newContext();
  const page = await context.newPage();
  const locator = Object.getPrototypeOf(page.locator('body'));
  await context.close();
  if (locator.pressAfterFrames) return;
  const click = locator.click;
  locator.pressAfterFrames = true;
  locator.click = async function (options = {}) {
    await click.call(this, { ...options, trial: true });
    await this.page().evaluate(settle);
    return click.call(this, options);
  };
};

export const chromium = {
  launch: async (options) => {
    const browser = await real.chromium.launch(options);
    await pressAfterFrames(browser);
    return browser;
  }
};
`;

test(
  'the refused services pick check passes whether or not the page draws frames between a click and its press',
  { skip: !process.env.PLAYWRIGHT_PATH },
  (t) => {
    const folder = mkdtempSync(join(tmpdir(), 'refused-pick-frames-'));
    t.after(() => rmSync(folder, { recursive: true, force: true }));
    const standIn = join(folder, 'playwright-core.mjs');
    writeFileSync(standIn, framesBeforePress(process.env.PLAYWRIGHT_PATH));

    const runs = [
      {
        order: 'the press in the frame of its scroll',
        playwrightPath: process.env.PLAYWRIGHT_PATH
      },
      { order: 'frames drawn between the scroll and the press', playwrightPath: standIn }
    ];
    // Without this the inner run reports to this test runner instead of printing its results.
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const wrong = [];
    for (const { order, playwrightPath } of runs) {
      const run = spawnSync(process.execPath, ['--test', '--test-reporter=tap', CHECK], {
        cwd: WEB,
        encoding: 'utf8',
        env: { ...env, PLAYWRIGHT_PATH: playwrightPath }
      });
      const output = `${run.stdout}${run.stderr}`;
      const skipped = !/^# skipped 0$/m.test(output);
      if (run.status !== 0 || skipped) {
        const reasons = output
          .split('\n')
          .filter((line) =>
            /waiting for locator\(|intercepts pointer events|detached from the DOM|Timeout \d+ms exceeded|AssertionError/.test(
              line
            )
          )
          .map((line) => line.trim())
          .filter((line, index, lines) => lines.indexOf(line) === index);
        wrong.push(
          `with ${order} the check ${skipped ? 'ran no test' : `exits ${run.status}`}: ${reasons.join(' | ')}`
        );
      }
    }
    assert.deepEqual(wrong, [], 'the refused services pick check across press timings');
  }
);
