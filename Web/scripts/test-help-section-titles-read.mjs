import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio, flatten } from './contrast.mjs';
import { openDemo } from './downloads-demo.mjs';
import { answers, openClients, showing, showTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// The help popovers' section titles, in the built app (run `npm run build` first), in a dark and a
// light theme: every section title in every help popover on the Dashboard and the Downloads page
// (filled by the app's own Demo Mode) and in the prefill traffic help of Management > Clients
// draws at 4.5:1 or more on the fill behind it, and the prefill traffic help sets its list at its
// paragraphs' size. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium
// is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const prefill = 'management.sections.clients.prefill';
const THEMES = ['dark-default', 'light-default'];
const TEXT_FLOOR = 4.5;
const TRIGGER = '.help-popover-trigger';

/**
 * Runs in the page: for each open help popover, each section title's text, color and fills from
 * the title out to its first solid ancestor, and the font sizes of its paragraphs and list items.
 */
const openHelp = () =>
  [...globalThis.document.querySelectorAll('.help-popover')]
    .filter((element) => element.getBoundingClientRect().height > 0)
    .map((popover) => ({
      titles: [...popover.querySelectorAll('.help-section-title')].map((title) => {
        const fills = [];
        for (let element = title; element; element = element.parentElement) {
          const fill = globalThis.getComputedStyle(element).backgroundColor;
          if (fill !== 'rgba(0, 0, 0, 0)') fills.push(fill);
          if (/^rgb\(/.test(fill)) break;
        }
        return {
          text: title.textContent.trim(),
          color: globalThis.getComputedStyle(title).color,
          fills
        };
      }),
      paragraphs: [...popover.querySelectorAll('p')].map(
        (element) => globalThis.getComputedStyle(element).fontSize
      ),
      items: [...popover.querySelectorAll('li')].map(
        (element) => globalThis.getComputedStyle(element).fontSize
      )
    }));

/** The section titles of `popovers` that draw under the text floor, each as a line naming where. */
const dimTitles = (popovers, where) =>
  popovers.flatMap(({ titles }) =>
    titles
      .map((title) => {
        const ground = flatten(title.fills);
        return { ...title, ratio: contrastRatio(flatten([title.color, ...title.fills]), ground) };
      })
      .filter(({ ratio }) => ratio < TEXT_FLOOR)
      .map(
        ({ text, ratio, color }) =>
          `${where}: the section title "${text}" draws ${ratio}:1 (${color}), under ${TEXT_FLOOR}:1`
      )
  );

test(
  'every help popover section title reads at 4.5:1, and the prefill traffic help sets its list at the paragraph size',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let titles = 0;
      for (const theme of THEMES) {
        const stub = answers();
        stub['/api/user-preferences'] = { ...stub['/api/user-preferences'], selectedTheme: theme };
        const clients = await openClients(browser, {
          width: 1280,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(stub)
        });
        try {
          const { page } = clients;
          await page
            .getByText(t('management.sections.clients.list.prefillTraffic'), { exact: true })
            .first()
            .click();
          await page
            .locator('.split-view-detail')
            .getByRole('button', { name: t(`${prefill}.helpLabel`), exact: true })
            .click();
          await page.locator('.help-popover li').first().waitFor();
          await page.evaluate(settle);
          const popovers = await page.evaluate(openHelp);
          titles += popovers.reduce((sum, popover) => sum + popover.titles.length, 0);
          wrong.push(...dimTitles(popovers, `${theme}, prefill traffic help`));
          for (const { paragraphs, items } of popovers) {
            for (const size of new Set(items.filter((item) => !paragraphs.includes(item)))) {
              wrong.push(
                `${theme}, prefill traffic help: the list draws at ${size}, not the paragraphs' ${[...new Set(paragraphs)].join(', ')}`
              );
            }
          }
        } finally {
          await clients.context.close();
        }

        const { context, page } = await openDemo(browser, { width: 1440, theme });
        try {
          for (const tab of ['dashboard', 'downloads']) {
            assert.ok(await showTab(page, tab, showing(page, TRIGGER)), `${tab} never drew`);
            const count = await page.locator(TRIGGER).count();
            for (let index = 0; index < count; index += 1) {
              const trigger = page.locator(TRIGGER).nth(index);
              if (!(await trigger.isVisible())) continue;
              await trigger.scrollIntoViewIfNeeded();
              await trigger.click();
              await page.evaluate(settle);
              const popovers = await page.evaluate(openHelp);
              titles += popovers.reduce((sum, popover) => sum + popover.titles.length, 0);
              wrong.push(...dimTitles(popovers, `${theme}, ${tab} help ${index + 1}`));
              await page.keyboard.press('Escape');
              await page.evaluate(settle);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.ok(titles > 0, 'no help popover section title was found');
      assert.deepEqual(
        wrong,
        [],
        `help popover text reads too faint or too small:\n${wrong.join('\n')}`
      );
    })
);
