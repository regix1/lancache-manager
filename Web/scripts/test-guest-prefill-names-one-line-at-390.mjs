import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openUsers, pickRow, withGuest } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked and
// measures each prefill service row of the Users page: at 390x844 on Guest access, the service name
// stays on one line beside its switch, and the switch keeps its 196px width; on Guest access and on
// a guest's own pane, from 320 to 1440px, the switch stands beside the whole name, or under it where
// the two do not fit one line. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const SWITCH_WIDTH = 196;

/**
 * Runs in the page. Each drawn prefill service row: its name, the name's line count, and where the
 * name's text, its switch and the row end. The text is measured, not its column: a name too long
 * for its column is painted past it.
 */
const serviceRows = () =>
  [...globalThis.document.querySelectorAll('.users-svc')]
    .filter((row) => row.getClientRects().length > 0)
    .map((row) => {
      const name = row.querySelector('.users-svc__name');
      const range = globalThis.document.createRange();
      range.selectNodeContents(name);
      const nameBox = range.getBoundingClientRect();
      const switchBox = name.nextElementSibling.getBoundingClientRect();
      return {
        name: name.textContent,
        lines: new Set([...range.getClientRects()].map((line) => Math.round(line.top))).size,
        nameRight: nameBox.right,
        nameBottom: nameBox.bottom,
        rowRight: row.getBoundingClientRect().right,
        switchLeft: switchBox.left,
        switchRight: switchBox.right,
        switchTop: switchBox.top,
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

for (const [pane, title] of [
  ['Guest access', 'activeSessions.access.title'],
  ['a guest', 'activeSessions.filters.guest']
]) {
  test(
    `from 320 to 1440 no switch covers a prefill service name on ${pane}`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      const wrong = [];
      await withBrowser(async (browser) => {
        const translate = translator('en');
        const { context, page } = await openUsers(browser, {
          width: 1440,
          language: 'en',
          route: server(withGuest())
        });
        try {
          await pickRow(page, translate, translate(title));
          for (const width of [320, 360, 380, 390, 768, 1440]) {
            await page.setViewportSize({ width, height: 900 });
            await page.evaluate(settle);
            const rows = await page.evaluate(serviceRows);
            assert.equal(rows.length, 5, `${width}: the five prefill services are drawn`);
            for (const row of rows) {
              const at = `${width}: "${row.name}"`;
              const beside = row.sameLine && row.switchLeft - row.nameRight >= 8;
              if (row.lines !== 1) wrong.push(`${at} takes ${row.lines} lines`);
              if (width >= 380 && !beside) wrong.push(`${at} is not beside its switch`);
              if (!beside && row.switchTop < row.nameBottom) wrong.push(`${at} meets its switch`);
              if (Math.max(row.nameRight, row.switchRight) > row.rowRight + 0.5) {
                wrong.push(`${at} runs past its row`);
              }
              if (row.switchWidth !== SWITCH_WIDTH) {
                wrong.push(`${at} has a switch of ${row.switchWidth}px`);
              }
            }
          }
        } finally {
          await context.close();
        }
      });
      assert.deepEqual(wrong, []);
    }
  );
}
