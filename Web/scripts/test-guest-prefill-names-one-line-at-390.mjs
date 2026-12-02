import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openUsers, pickRow } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium at 390x844 with every API answer
// faked, goes to Users > Guest access and measures each prefill service row: the service name
// stays on one line beside its switch, and the switch keeps its 196px width. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const SWITCH_WIDTH = 196;

/** Runs in the page. Each drawn prefill service row: its name, the name's line count, the switch. */
const serviceRows = () =>
  [...globalThis.document.querySelectorAll('.users-svc--two:not(.users-svc-head)')]
    .filter((row) => row.getClientRects().length > 0)
    .map((row) => {
      const name = row.querySelector('.users-svc__name');
      const range = globalThis.document.createRange();
      range.selectNodeContents(name);
      const nameBox = name.getBoundingClientRect();
      const switchBox = name.nextElementSibling.getBoundingClientRect();
      return {
        name: name.textContent,
        lines: new Set([...range.getClientRects()].map((line) => Math.round(line.top))).size,
        nameRight: nameBox.right,
        switchLeft: switchBox.left,
        switchWidth: Math.round(switchBox.width),
        sameLine:
          Math.abs(nameBox.top + nameBox.height / 2 - (switchBox.top + switchBox.height / 2)) < 4
      };
    });

test(
  'at 390 every prefill service name sits on one line beside its full-width switch',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const translate = translator(language);
        const { context, page } = await openUsers(browser, {
          width: 390,
          language,
          route: server(answers())
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), 390, 'viewport width');
          await pickRow(page, translate, translate('activeSessions.access.title'));
          const rows = await page.evaluate(serviceRows);
          assert.ok(rows.length >= 5, `${language}: the five prefill services are drawn`);
          for (const row of rows) {
            if (row.lines !== 1) wrong.push(`${language}: "${row.name}" takes ${row.lines} lines`);
            if (!row.sameLine) wrong.push(`${language}: "${row.name}" is not beside its switch`);
            if (row.nameRight > row.switchLeft) {
              wrong.push(`${language}: "${row.name}" runs into its switch`);
            }
            if (row.switchWidth !== SWITCH_WIDTH) {
              wrong.push(`${language}: the switch of "${row.name}" is ${row.switchWidth}px`);
            }
          }
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(wrong, []);
  }
);
