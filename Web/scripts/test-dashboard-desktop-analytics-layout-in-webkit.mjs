import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { runTestFile } from './run-test-file.mjs';

// Runs `test-dashboard-desktop-analytics-layout.mjs` in WebKit: Safari lays out flex cells
// differently from Chromium, so the Dashboard's desktop layout is checked in both. The browser
// tests launch `chromium` from PLAYWRIGHT_PATH, so the run gets a module in a temporary folder that
// hands them WebKit under that name. Runs only with PLAYWRIGHT_PATH set.

const LAYOUT_TEST = 'test-dashboard-desktop-analytics-layout.mjs';

test(
  'the desktop Dashboard layout checks pass in WebKit',
  { skip: !process.env.PLAYWRIGHT_PATH, timeout: 900000 },
  () => {
    const folder = mkdtempSync(join(tmpdir(), 'webkit-layout-'));
    try {
      const webkitModule = join(folder, 'webkit-as-chromium.mjs');
      writeFileSync(
        webkitModule,
        `export { webkit as chromium } from ${JSON.stringify(
          pathToFileURL(process.env.PLAYWRIGHT_PATH).href
        )};\n`
      );
      const run = runTestFile(LAYOUT_TEST, { PLAYWRIGHT_PATH: webkitModule });
      assert.equal(run.status, 0, `${LAYOUT_TEST} failed in WebKit:\n${run.output.slice(-4000)}`);
      assert.match(run.output, /ℹ skipped 0/, `${LAYOUT_TEST} skipped a test in WebKit`);
      assert.doesNotMatch(run.output, /ℹ pass 0\b/, `${LAYOUT_TEST} ran no test in WebKit`);
    } finally {
      rmSync(folder, { recursive: true, force: true });
    }
  }
);
