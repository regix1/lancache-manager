import assert from 'node:assert/strict';
import test from 'node:test';
import { LIVING_ROOM, openClients, pickRow, withLivingRoom } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, picks
// uitest-desk on Management > Clients and types part of an address Living Room PC holds into its
// address picker. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const translate = translator('en');

const WIDTHS = [1440, 390];

/** Living Room PC's two addresses (tab-page.mjs `withLivingRoom`), and one address nobody holds. */
const HELD = ['192.168.1.20', '192.168.1.21'];
const FREE = '192.168.1.51';

const seenClient = (clientIp) => ({
  clientIp,
  totalCacheHitBytes: 1e9,
  totalCacheMissBytes: 1e8,
  totalBytes: 1.1e9,
  cacheHitPercent: 90,
  totalDownloads: 4,
  lastActivityUtc: new Date().toISOString(),
  isGrouped: false
});

/** Runs in the page. Each picker row of the open pane: its address text, and whether it is disabled. */
const pickerRows = () =>
  [...globalThis.document.querySelectorAll('.split-view-detail [role="option"]')]
    .filter((row) => row.getClientRects().length > 0)
    .map((row) => ({
      text: row.textContent ?? '',
      disabled: row.getAttribute('aria-disabled') === 'true'
    }));

test(
  'typing part of an address another client holds shows it as a disabled row naming that client',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openClients(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({
            ...withLivingRoom(),
            '/api/stats/clients': [...HELD, FREE].map(seenClient)
          })
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
          await pickRow(page, translate, 'uitest-desk');
          const pane = page.locator('.split-view-detail').locator('visible=true').first();

          // Nothing is typed and the picker is closed: no list of addresses shows.
          if ((await pane.locator('[role="listbox"]').count()) > 0) {
            wrong.push(`at ${width} a listbox shows before the picker opens`);
          }

          await pane
            .getByRole('button', {
              name: translate('management.sections.clients.pane.addAddresses'),
              exact: true
            })
            .click();
          await page.evaluate(settle);
          await pane
            .getByRole('textbox', {
              name: translate('modals.clientGroup.placeholders.searchAddresses'),
              exact: true
            })
            .fill('192.168.1.');
          await page
            .waitForFunction(
              (count) =>
                globalThis.document.querySelectorAll('.split-view-detail [role="option"]')
                  .length !== count,
              1,
              { timeout: 5000 }
            )
            .catch(() => undefined);
          await page.evaluate(settle);

          const rows = await page.evaluate(pickerRows);
          for (const address of HELD) {
            const row = rows.find((entry) => entry.text.includes(address));
            if (row === undefined) {
              wrong.push(`at ${width} typing "192.168.1." lists no row for ${address}`);
              continue;
            }
            if (!row.disabled) wrong.push(`at ${width} the row of ${address} can be picked`);
            const owner = translate('modals.clientGroup.messages.alreadyNamed', {
              address,
              nickname: LIVING_ROOM
            });
            if (!row.text.includes(owner)) {
              wrong.push(`at ${width} the row of ${address} reads ${JSON.stringify(row.text)}`);
            }
          }
          const free = rows.find((entry) => entry.text.includes(FREE));
          if (free === undefined || free.disabled) {
            wrong.push(`at ${width} the row of ${FREE} is missing or disabled`);
          }

          // Only the address this client can take counts toward "add all".
          const addAll = translate('modals.clientGroup.actions.addAllMatching', { count: 1 });
          if ((await pane.getByText(addAll, { exact: true }).count()) !== 1) {
            wrong.push(`at ${width} the picker does not read "${addAll}"`);
          }

          // A held row takes no click: a picked row leaves the list, so it is still there after one.
          const heldRow = pane.locator('[role="option"]', { hasText: HELD[0] }).first();
          if ((await heldRow.count()) > 0) {
            await heldRow.click({ force: true });
            await page.evaluate(settle);
            const after = await page.evaluate(pickerRows);
            if (!after.some((entry) => entry.text.includes(HELD[0]))) {
              wrong.push(`at ${width} clicking the row of ${HELD[0]} picked it`);
            }
          }
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(wrong, [], 'held addresses show as disabled rows naming their client');
  }
);
