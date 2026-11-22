import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openClients, openUsers, showList } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, at 390
// by 844, on the Users page and on Management > Clients. It picks a pane that ends in a Save bar,
// scrolls the split card's foot into view, and checks that the card ends on the bar: no frame of
// card shows below the Save bar. Runs only with PLAYWRIGHT_PATH set to a playwright-core install
// whose Chromium is downloaded.

const translate = translator('en');

/**
 * Runs in the page. How far the visible split card's inner bottom edge sits below the bottom edge
 * of its pane's Save bar, in CSS pixels.
 */
const frameBelowSaveBar = () => {
  const document = globalThis.document;
  const card = [...document.querySelectorAll('.split-view-card')].find(
    (element) => element.getClientRects().length > 0
  );
  const bar = [...document.querySelectorAll('.split-view-detail .save-bar')].find(
    (element) => element.getClientRects().length > 0
  );
  if (!card || !bar) return { width: globalThis.innerWidth, found: false };
  const cardBottom =
    card.getBoundingClientRect().bottom -
    (parseFloat(globalThis.getComputedStyle(card).borderBottomWidth) || 0);
  return {
    width: globalThis.innerWidth,
    found: true,
    gap: Math.round((cardBottom - bar.getBoundingClientRect().bottom) * 100) / 100
  };
};

const pages = [
  { name: 'Users', open: openUsers, title: translate('activeSessions.access.title') },
  {
    name: 'Clients',
    open: openClients,
    title: translate('management.sections.clients.list.prefillTraffic')
  }
];

test(
  'on a phone the Users and Clients split cards end on the Save bar of the picked pane',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const framed = [];
      for (const { name, open, title } of pages) {
        const { context, page } = await open(browser, {
          width: 390,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(answers())
        });
        try {
          await showList(page, translate);
          await page
            .locator('.split-view li > button', { has: page.getByText(title, { exact: true }) })
            .first()
            .click();
          await page.locator('.split-view-detail .save-bar').first().waitFor();
          await page.evaluate(() => {
            globalThis.document.querySelector('.split-view-card').scrollIntoView({ block: 'end' });
          });
          await page.evaluate(settle);
          const measured = await page.evaluate(frameBelowSaveBar);
          assert.equal(measured.width, 390, `the ${name} page opens 390 wide`);
          assert.ok(measured.found, `the ${name} page shows a split card and a Save bar`);
          if (measured.gap > 0.5) {
            framed.push(
              `${name} page, "${title}" pane: the split card ends ${measured.gap}px below the Save bar`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(framed, [], 'these split cards show a frame of card below the Save bar');
    })
);
