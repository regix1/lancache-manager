import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, detail, openClients, pickRow, withLivingRoom } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked and reads
// the Management > Clients pane the way a person reads it. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const translate = translator('en');

const WIDTHS = [1440, 390];

/** Addresses the install has seen, and the reverse name the server knows for one of them. */
const SEEN = ['192.168.1.51', '192.168.1.60', '192.168.1.102'];
const LAPTOP = '192.168.1.51';
const LAPTOP_NAME = 'jons-laptop';

const seenClients = SEEN.map((clientIp, index) => ({
  clientIp,
  totalCacheHitBytes: 1e9 * (10 - index),
  totalCacheMissBytes: 1e8 * (index + 1),
  totalBytes: 1e9 * (10 - index) + 1e8 * (index + 1),
  cacheHitPercent: 80,
  totalDownloads: 10 + index,
  lastActivityUtc: new Date(Date.now() - 3600 * 1000 * index).toISOString(),
  isGrouped: false
}));

const hostnames = {
  enabled: true,
  hostnames: { [LAPTOP]: `${LAPTOP_NAME}.lan` },
  reason: 'someUnnamed',
  settings: { resolver: null, guestAccess: false, routerLookup: true, dockerLookup: true }
};

/** Opens Management > Clients at `width` with `overrides` laid over the shared answers. */
const openPane = (browser, width, overrides) =>
  openClients(browser, {
    width,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route: server({ ...answers(), ...overrides })
  });

/** Starts a new nickname from the list foot and settles. */
const addNickname = async (page) => {
  await page
    .locator('.split-view-list-foot')
    .getByRole('button', {
      name: translate('management.sections.clients.addNickname'),
      exact: true
    })
    .click();
  await page.evaluate(settle);
};

/**
 * Runs in the page. Where the glyphs of the deepest visible element of the open pane whose text is
 * `text` start, and where the title of the section holding it starts, in CSS pixels.
 */
const lineAndTitleLeft = (text) => {
  const visible = (element) => element.getClientRects().length > 0;
  const pane = globalThis.document.querySelector('.split-view-detail');
  const holders = [...pane.querySelectorAll('*')].filter(
    (element) => visible(element) && element.textContent.trim() === text
  );
  const line = holders.find(
    (element) => !holders.some((other) => other !== element && element.contains(other))
  );
  if (line === undefined) return null;
  const glyphs = globalThis.document.createRange();
  glyphs.selectNodeContents(line);
  const title = line.closest('section')?.querySelector(':scope > h3');
  return {
    line: glyphs.getBoundingClientRect().left,
    title: title ? title.getBoundingClientRect().left : null
  };
};

test(
  "a nickname with no addresses starts its empty line on the pane's left edge",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const empty = translate('management.sections.clients.noAddressesYet');
    const offEdge = [];
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openPane(browser, width, {
          '/api/client-groups': [],
          '/api/stats/clients': seenClients
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
          await addNickname(page);
          const left = await page.evaluate(lineAndTitleLeft, empty);
          assert.notEqual(left, null, `the new nickname's pane at ${width} shows "${empty}"`);
          assert.notEqual(left.title, null, `"${empty}" at ${width} sits in a titled section`);
          if (Math.abs(left.line - left.title) > 1)
            offEdge.push(
              `at ${width} "${empty}" starts ${(left.line - left.title).toFixed(1)} px right of ` +
                `the Addresses title`
            );
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(offEdge, [], "the empty line starts on the pane's left edge");
  }
);

test(
  'typing the machine name a picker row shows finds that row',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const noMatch = [];
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openPane(browser, width, {
          '/api/client-groups': [],
          '/api/stats/clients': seenClients,
          '/api/clients/hostnames': hostnames
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
          await addNickname(page);
          const addAddresses = page
            .getByRole('button', {
              name: translate('management.sections.clients.pane.addAddresses'),
              exact: true
            })
            .locator('visible=true')
            .first();
          if ((await addAddresses.getAttribute('aria-expanded')) !== 'true') {
            await addAddresses.click();
            await page.evaluate(settle);
          }
          const list = page.locator('.split-view-detail [role="listbox"]').first();
          const laptopRow = list.locator('[role="option"]', { hasText: LAPTOP });
          assert.ok(
            ((await laptopRow.first().textContent()) ?? '').includes(LAPTOP_NAME),
            `before the search at ${width} the row of ${LAPTOP} shows the name ${LAPTOP_NAME}`
          );

          await page
            .getByRole('textbox', {
              name: translate('modals.clientGroup.placeholders.searchAddresses'),
              exact: true
            })
            .locator('visible=true')
            .first()
            .fill(LAPTOP_NAME);
          // The list follows the search box a moment later; it is read once it has narrowed.
          await page.waitForFunction(
            (seen) =>
              globalThis.document.querySelectorAll('.split-view-detail [role="option"]').length <
              seen,
            SEEN.length,
            { timeout: 5000 }
          );
          await page.evaluate(settle);

          if ((await laptopRow.count()) === 0) {
            const picker = (await page.locator('.split-view-detail').innerText())
              .split('\n')
              .map((line) => line.trim())
              .filter((line) => line !== '');
            noMatch.push(
              `at ${width} typing "${LAPTOP_NAME}" lists no row for ${LAPTOP}; the pane reads ` +
                JSON.stringify(picker.slice(-6))
            );
          }
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(noMatch, [], 'a typed machine name finds the row that shows it');
  }
);

test(
  "a client's Stats section is its All traffic row with its controls, and no prefill rule of its own",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const [desk, livingRoom] = withLivingRoom()['/api/client-groups'];
    const choices = ['modeCount', 'modeExclude', 'modeHide'].map((key) =>
      translate(`management.sections.clients.${key}`)
    );
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        // Prefill traffic is set for every address, and Living Room PC's addresses disagree, so
        // its row opens its per-address settings.
        const { context, page } = await openPane(browser, width, {
          '/api/client-groups': [desk, livingRoom],
          '/api/stats/exclusions': {
            ips: [],
            rules: [
              { ip: '', mode: 'hide', traffic: 'prefill', services: [] },
              { ip: '192.168.1.20', mode: 'hide', traffic: 'all', services: [] },
              { ip: '192.168.1.21', mode: 'exclude', traffic: 'all', services: [] }
            ],
            unmeasuredPrefillPlatforms: []
          }
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
          for (const nickname of [desk.nickname, livingRoom.nickname]) {
            await pickRow(page, translate, nickname);
            const pane = detail(page);
            const rows = await pane.locator('.clients-exclusion-row').evaluateAll((found) =>
              found.map((row) => ({
                title: row.querySelector('.user-settings-field-label')?.textContent.trim(),
                radios: [
                  ...row.querySelectorAll(':scope > [role="radiogroup"] [role="radio"]')
                ].map((radio) => radio.textContent.trim())
              }))
            );
            const where = `${nickname} at ${width}`;
            if (
              JSON.stringify(rows) !==
              JSON.stringify([
                { title: translate('management.sections.clients.trafficAll'), radios: choices }
              ])
            )
              wrong.push(`${where}: the Stats rows read ${JSON.stringify(rows)}`);
            // The only button the section holds is the per-address toggle of a client with two
            // addresses: no add button and no services picker.
            const buttons = await pane
              .locator('section')
              .filter({
                has: page.getByRole('heading', {
                  name: translate('management.sections.clients.sections.stats'),
                  exact: true
                })
              })
              .getByRole('button')
              .allTextContents();
            const toggles = ['byAddress', 'hideByAddress'].map((key) =>
              translate(`management.sections.clients.pane.${key}`)
            );
            const others = buttons
              .map((text) => text.trim())
              .filter((text) => !toggles.includes(text));
            if (others.length > 0)
              wrong.push(`${where}: the Stats section holds the buttons ${JSON.stringify(others)}`);
          }
        } finally {
          await context.close();
        }
      }
    });
    assert.deepEqual(wrong, [], 'a client pane draws a prefill rule of its own');
  }
);
