import assert from 'node:assert/strict';
import test from 'node:test';
import { adminName, answers, openClients, openUsers, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked and reads
// the titled sections of the detail panes (Management > Clients, Users). Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');

const WIDTHS = [1440, 390];

/**
 * Runs in the page. For every titled section of the open detail pane: its title, the space from the
 * section before it to its title, and the largest space between two items inside it.
 */
const measureSections = () => {
  const visible = (element) => element.getClientRects().length > 0;
  return [...globalThis.document.querySelectorAll('.split-view-detail section')]
    .filter((section) => visible(section) && section.firstElementChild?.tagName === 'H3')
    .map((section) => {
      const items = [...section.children]
        .filter(visible)
        .map((item) => item.getBoundingClientRect());
      const inside = items.slice(1).map((item, index) => item.top - items[index].bottom);
      const before = section.previousElementSibling;
      return {
        title: section.firstElementChild.textContent.trim(),
        above:
          before !== null && visible(before)
            ? items[0].top - before.getBoundingClientRect().bottom
            : null,
        inside: Math.max(0, ...inside)
      };
    });
};

/** Each pane this test reads: its name and how to open it at a width. */
const PANES = [
  {
    name: 'client pane',
    open: async (browser, width) => {
      const opened = await openClients(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(answers())
      });
      await pickRow(opened.page, translate, 'uitest-desk');
      return opened;
    }
  },
  {
    name: 'Users pane',
    open: async (browser, width) => {
      const opened = await openUsers(browser, { width, language: 'en', route: server(answers()) });
      await pickRow(opened.page, translate, adminName);
      return opened;
    }
  }
];

test(
  'every pane section title sits clearly apart from the section above it',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const measured = [];
    const crowded = [];
    await withBrowser(async (browser) => {
      for (const pane of PANES) {
        for (const width of WIDTHS) {
          const { context, page } = await pane.open(browser, width);
          try {
            await page.evaluate(settle);
            assert.equal(
              await page.evaluate(() => globalThis.innerWidth),
              width,
              `viewport width for the ${pane.name}`
            );
            const sections = await page.evaluate(measureSections);
            for (const [index, section] of sections.entries()) {
              if (section.above === null || index === 0) continue;
              const largestInside = Math.max(section.inside, sections[index - 1].inside);
              measured.push(`${pane.name} ${section.title} at ${width}`);
              // The space that separates two sections has to be at least twice the largest space inside either of
              // them, or the title reads as one more line of the section above it.
              if (section.above < 2 * largestInside - 0.5) {
                crowded.push(
                  `${pane.name} at ${width}: "${section.title}" sits ${section.above.toFixed(1)} px under the section ` +
                    `above it, while items inside these two sections sit up to ${largestInside.toFixed(1)} px apart`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
    });
    assert.ok(
      measured.some((name) => name.startsWith('client pane')),
      'the client pane has titled sections with a section above them'
    );
    assert.deepEqual(crowded, [], 'each section title is set apart from the section above it');
  }
);

test(
  'a new nickname with no addresses anywhere does not say the same empty line twice',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        // The install has seen no address and has no nickname yet.
        const { context, page } = await openClients(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server({ ...answers(), '/api/client-groups': [], '/api/stats/clients': [] })
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport width');
          await page
            .locator('.split-view-list-foot')
            .getByRole('button', {
              name: translate('management.sections.clients.addNickname'),
              exact: true
            })
            .click();
          await page.evaluate(settle);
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
          assert.equal(
            await addAddresses.getAttribute('aria-expanded'),
            'true',
            'the address picker is open'
          );

          const lines = (await page.locator('.split-view-detail').innerText())
            .split('\n')
            .map((line) => line.trim())
            .filter((line) => line !== '');
          const repeated = [
            ...new Set(lines.filter((line, index) => lines.indexOf(line) !== index))
          ];
          assert.deepEqual(
            repeated,
            [],
            `the new nickname's pane at ${width} says the same line twice`
          );
        } finally {
          await context.close();
        }
      }
    });
  }
);
