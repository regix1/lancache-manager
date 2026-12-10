import assert from 'node:assert/strict';
import test from 'node:test';
import { pickAnswers } from './clients-new-nickname.mjs';
import { resolveTokens, toHsb } from './contrast.mjs';
import { hoverTextIssues, measureHover } from './hover-look.mjs';
import { downloadsRoute, themeAnswers } from './live-refetch-harness.mjs';
import { answers as statusCheckAnswers } from './status-check-page.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Pointing at a row or tile that holds text, or moving onto a dropdown option with the arrow keys,
// keeps every text in it that reads at least 4.5:1 at rest at 4.5:1 or more against the fill it
// then sits on. In a dark theme the fill also lifts no further
// above its resting fill than the theme's tertiary surface stands from its secondary one, the
// quiet step the app's other rows take. Each item is read where the app draws it, in the built app
// (run `npm run build` first) with every answer stubbed, at 1440 px in dark-default, light-default
// and graphite. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const THEMES = [
  { id: 'dark-default', dark: true },
  { id: 'light-default', dark: false },
  { id: 'graphite', dark: true }
];
// A fill that moves less than this many brightness points has not changed.
const UNCHANGED_STEP = 0.5;

const t = translator('en');

// A list row that is not the picked one, whose own fill would hide the hover.
const UNPICKED = '.list-row:not([aria-current="true"])';

/** Opens the GitHub projects menu in the header once and returns it. */
const gitHubProjects = async (page) => {
  const menu = page.locator('.github-dropdown');
  if ((await menu.count()) === 0) {
    await page
      .getByRole('button', { name: t('nav.githubProjects.ariaLabel'), exact: true })
      .filter({ visible: true })
      .first()
      .click();
    await menu.waitFor();
  }
  return menu;
};

/** Opens the Status Check page's known-domains menu once and returns its list. */
const knownDomains = async (page) => {
  const trigger = page.getByRole('combobox', {
    name: t('management.sections.statusCheck.browseDomains'),
    exact: true
  });
  if ((await trigger.getAttribute('aria-expanded')) !== 'true') await trigger.click();
  const list = page.locator(`[id="${await trigger.getAttribute('aria-controls')}"]`);
  await list.waitFor();
  return list;
};

/**
 * Opens the header's refresh rate menu, whose options carry a description and a right-hand label,
 * from the keyboard, which lands on the row after the picked one, and reads the row after that as
 * one more arrow key moves onto it.
 */
const arrowPick = async (page) => {
  const trigger = page
    .getByRole('combobox', { name: t('common.refreshRate.title'), exact: true })
    .filter({ visible: true })
    .first();
  await page.mouse.move(10, 10);
  await trigger.focus();
  await page.keyboard.press('ArrowDown');
  await page.evaluate(settle);
  const rows = page.locator(
    `[id="${await trigger.getAttribute('aria-controls')}"] [role="option"]`
  );
  const ids = await rows.evaluateAll((list) => list.map((row) => row.id));
  const next = ids.indexOf(await trigger.getAttribute('aria-activedescendant')) + 1;
  assert.ok(next > 0 && next < ids.length, 'the arrow key landed on a row with one after it');
  const measured = await measureHover(page, rows.nth(next), () => page.keyboard.press('ArrowDown'));
  assert.equal(
    await trigger.getAttribute('aria-activedescendant'),
    ids[next],
    'the second arrow key moved onto the row that was read'
  );
  await page.keyboard.press('Escape');
  return measured;
};

// Each page an item is drawn on, how it opens, and how each item on it is read.
const PAGES = [
  {
    open: (theme) => ({
      route: downloadsRoute({
        '/api/user-preferences': themeAnswers(theme)['/api/user-preferences']
      }),
      tab: 'downloads',
      stored: { lancache_downloads_view_mode: 'retro' },
      shown: '.retro-row'
    }),
    members: [
      {
        name: 'Retro row',
        measure: (page) =>
          measureHover(page, page.locator('.retro-row:not(.retro-row-alt)').first())
      },
      {
        name: 'Retro striped row',
        measure: (page) => measureHover(page, page.locator('.retro-row.retro-row-alt').first())
      },
      { name: 'refresh rate option picked with the arrow keys', measure: arrowPick },
      {
        name: 'GitHub projects installable row',
        measure: async (page) =>
          measureHover(page, (await gitHubProjects(page)).locator('.github-repo-item').first())
      },
      {
        name: 'GitHub projects dependency row',
        measure: async (page) =>
          measureHover(page, (await gitHubProjects(page)).locator('.github-repo-item').last())
      }
    ]
  },
  {
    open: (theme) => {
      const clients = pickAnswers();
      return {
        route: server(
          themeAnswers(theme, {
            '/api/stats/clients': clients['/api/stats/clients'],
            '/api/clients/hostnames': clients['/api/clients/hostnames']
          })
        ),
        tab: 'management',
        stored: { 'management-active-section': 'clients' },
        shown: '.clients-split .list-rows--items .list-row'
      };
    },
    members: [
      {
        name: 'Clients list settings row',
        measure: (page) =>
          measureHover(page, page.locator(`.list-rows--settings ${UNPICKED}`).first())
      },
      {
        name: 'Clients list row',
        measure: (page) => measureHover(page, page.locator(`.list-rows--items ${UNPICKED}`).first())
      },
      {
        name: 'Clients list row lit from its checkbox',
        measure: async (page) => {
          const item = page
            .locator('.list-rows--items li')
            .filter({ has: page.locator('.list-row-check') })
            .filter({ hasNot: page.locator('[aria-current="true"]') })
            .first();
          return measureHover(page, item.locator('.list-row'), async () => {
            const box = await item.locator('.list-row-check').boundingBox();
            await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
          });
        }
      }
    ]
  },
  {
    open: (theme) => ({
      route: server(themeAnswers(theme)),
      tab: 'management',
      stored: { 'management-active-section': 'preferences' },
      shown: `text=${t('management.themes.tabs.customize')}`
    }),
    members: [
      {
        name: 'theme color-group tile',
        measure: async (page) => {
          const heading = page.getByRole('heading', {
            name: t('management.themes.customize.colorGroups'),
            exact: true
          });
          await page
            .getByText(t('management.themes.tabs.customize'), { exact: true })
            .first()
            .click();
          await heading.waitFor();
          // The heading's block ends with the grid of tiles.
          return measureHover(page, heading.locator('xpath=../div[last()]/*[1]'));
        }
      }
    ]
  },
  {
    open: (theme) => ({
      route: server(
        themeAnswers(theme, {
          '/api/status-check': statusCheckAnswers['/api/status-check'],
          '/api/status-check/domains': statusCheckAnswers['/api/status-check/domains']
        })
      ),
      tab: 'management',
      stored: { 'management-active-section': 'status-check' },
      shown: `.management-content [aria-label="${t('management.sections.statusCheck.browseDomains')}"]`
    }),
    members: [
      {
        name: 'dropdown option',
        measure: async (page) =>
          measureHover(page, (await knownDomains(page)).locator('[role="option"]').nth(1))
      },
      {
        name: 'dropdown submenu option',
        measure: async (page) => {
          const parent = (await knownDomains(page)).locator('[role="option"]').first();
          await parent.click();
          const title = (await parent.locator('span').first().textContent()).trim();
          const submenu = page.getByRole('listbox', { name: title, exact: true });
          await submenu.waitFor();
          return measureHover(page, submenu.locator('[role="option"]').nth(1));
        }
      }
    ]
  }
];

/** What `measured` breaks of the rule, as lines naming `where`. */
const hoverIssues = ({ where, dark, quietStep, measured }) => {
  const { restBrightness, hoverBrightness } = measured;
  const issues = hoverTextIssues(where, measured);
  if (dark && hoverBrightness - restBrightness > quietStep) {
    issues.push(
      `${where}: fill brightness ${restBrightness.toFixed(1)} -> ${hoverBrightness.toFixed(1)} points, past the quiet ${(quietStep - UNCHANGED_STEP).toFixed(1)}-point step`
    );
  }
  return issues;
};

test(
  'a hovered or arrow-picked text row keeps its text readable and its fill quiet in every theme',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      let read = 0;
      for (const { id: theme, dark } of THEMES) {
        for (const { open, members } of PAGES) {
          const { route, tab, stored, shown } = open(theme);
          const { context, page } = await openTab(browser, {
            width: 1440,
            language: 'en',
            stored: { lancache_selected_theme: theme, ...stored },
            route,
            tab,
            shown
          });
          try {
            assert.equal(
              await page.evaluate(() =>
                globalThis.document.documentElement.getAttribute('data-theme-id')
              ),
              theme,
              `expected active theme ${theme}`
            );
            const surfaces = await page.evaluate(resolveTokens, [
              '--theme-bg-secondary',
              '--theme-bg-tertiary'
            ]);
            const quietStep =
              Math.abs(
                toHsb(surfaces['--theme-bg-tertiary']).b - toHsb(surfaces['--theme-bg-secondary']).b
              ) + UNCHANGED_STEP;
            for (const { name, measure } of members) {
              const measured = await measure(page);
              read += 1;
              issues.push(
                ...hoverIssues({ where: `${theme}, ${name}`, dark, quietStep, measured })
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      const memberCount = PAGES.reduce((count, { members }) => count + members.length, 0);
      assert.ok(memberCount > 0, 'the check found items to read');
      assert.equal(read, THEMES.length * memberCount, 'every theme and item was read');
      assert.deepEqual(
        issues,
        [],
        `a hovered or arrow-picked row hides its text or lights up:\n${issues.join('\n')}`
      );
    })
);
