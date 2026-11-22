import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openClients, openTab, openUsers, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked and
// measures each plain empty state (the icon, title and hint block `EmptyState` draws when no
// variant is picked) that sits inside a bordered box: the client pane's address picker with no
// address to offer, the Users list on an empty filter and on a search that matches nothing, and
// the four empty lists of Management > Prefill sessions. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const translate = translator('en');

// visual-design-rules.md rule 39, "Keep content off the edges": content keeps 12 px from the inner
// edge of a card, pane, pane header, dialog or footer, and picker rows take the same 12 px.
const SIDE_ROOM = 12;

const WIDTHS = [1440, 390];

/**
 * Runs in the page. Every visible plain empty state, with the left and right ends of its drawn
 * text lines and the inner border edges of the nearest box around it that draws a side border.
 */
const measureEmptyStates = () => {
  const document = globalThis.document;
  const visible = (element) => element.getClientRects().length > 0;
  const sideBorder = (element) => {
    const style = globalThis.getComputedStyle(element);
    const width = (side) =>
      style[`border${side}Style`] === 'none' ? 0 : parseFloat(style[`border${side}Width`]);
    return { left: width('Left'), right: width('Right') };
  };
  return [...document.querySelectorAll('.text-center.py-8.text-themed-muted')]
    .filter(visible)
    .map((block) => {
      let box = block.parentElement;
      while (box !== null) {
        const border = sideBorder(box);
        if (border.left > 0 || border.right > 0) break;
        box = box.parentElement;
      }
      const lines = [];
      const walker = document.createTreeWalker(block, globalThis.NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
        if (node.textContent.trim() === '') continue;
        const range = document.createRange();
        range.selectNodeContents(node);
        for (const rect of range.getClientRects()) {
          if (rect.width > 0) lines.push({ left: rect.left, right: rect.right });
        }
      }
      if (box === null || lines.length === 0) {
        return { text: block.textContent.trim(), bordered: false };
      }
      const outer = box.getBoundingClientRect();
      const border = sideBorder(box);
      return {
        text: block.textContent.trim(),
        bordered: true,
        box: box.className,
        innerLeft: outer.left + border.left,
        innerRight: outer.right - border.right,
        textLeft: Math.min(...lines.map((line) => line.left)),
        textRight: Math.max(...lines.map((line) => line.right))
      };
    });
};

const prefillSessionAnswers = () => ({
  ...answers(),
  '/api/prefill-admin/sessions': { sessions: [], totalCount: 0, page: 1, pageSize: 20 },
  '/api/prefill-admin/sessions/active': [],
  '/api/prefill-admin/bans': [],
  '/api/system/prefill/persistent/list': [],
  '/api/system/schedules/scheduledPrefill/config': {
    version: 6,
    steam: { schedules: [] },
    epic: { schedules: [] },
    xbox: { schedules: [] },
    battleNet: { schedules: [] },
    riot: { schedules: [] }
  }
});

/** Each empty state this test opens: its name, how to open it at a width, and its title. */
const SITES = [
  {
    name: 'client pane address picker',
    // The one known address is the client's own, so the picker has nothing left to offer.
    title: translate('modals.clientGroup.emptyStates.everyAddressNamed'),
    open: async (browser, width) => {
      const opened = await openClients(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(answers())
      });
      await pickRow(opened.page, translate, 'uitest-desk');
      await opened.page
        .getByRole('button', {
          name: translate('management.sections.clients.pane.addAddresses'),
          exact: true
        })
        .locator('visible=true')
        .first()
        .click();
      return opened;
    }
  },
  {
    name: 'Users list with no guest',
    title: translate('user.panes.list.empty.guests'),
    open: async (browser, width) => {
      const opened = await openUsers(browser, {
        width,
        language: 'en',
        route: server(answers())
      });
      await opened.page
        .getByRole('radio', { name: new RegExp(translate('user.panes.list.filters.guests')) })
        .first()
        .click();
      return opened;
    }
  },
  {
    name: 'Users list with no search match',
    title: translate('user.panes.list.noMatch'),
    open: async (browser, width) => {
      const opened = await openUsers(browser, {
        width,
        language: 'en',
        route: server(answers())
      });
      await opened.page
        .getByRole('textbox', { name: translate('activeSessions.searchPlaceholder') })
        .first()
        .fill('no-such-user-here');
      return opened;
    }
  },
  ...[
    'management.prefillSessions.noActiveSessions',
    'management.prefillSessions.persistentSessions.noContainers',
    'management.prefillSessions.noSessionsFound',
    'management.prefillSessions.bannedUsers.noBannedUsers'
  ].map((key) => ({
    name: `Prefill sessions list (${key})`,
    title: translate(key),
    open: (browser, width) =>
      openTab(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'prefill-sessions' },
        route: server(prefillSessionAnswers()),
        tab: 'management',
        shown: `text="${translate(key)}"`
      })
  }))
];

test(
  'every plain empty state inside a bordered box keeps its text off the box sides',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const tooClose = [];
    const measuredSites = new Set();
    await withBrowser(async (browser) => {
      for (const site of SITES) {
        for (const width of WIDTHS) {
          const { context, page } = await site.open(browser, width);
          try {
            await page.getByText(site.title, { exact: true }).first().waitFor();
            await page.evaluate(settle);
            assert.equal(
              await page.evaluate(() => globalThis.innerWidth),
              width,
              `viewport width for ${site.name}`
            );
            const blocks = (await page.evaluate(measureEmptyStates)).filter(
              (block) => block.bordered && block.text.startsWith(site.title)
            );
            assert.ok(blocks.length > 0, `the ${site.name} empty state shows in a box at ${width}`);
            measuredSites.add(site.name);
            for (const block of blocks) {
              const left = block.textLeft - block.innerLeft;
              const right = block.innerRight - block.textRight;
              if (left < SIDE_ROOM - 0.5 || right < SIDE_ROOM - 0.5) {
                tooClose.push(
                  `${site.name} at ${width}: the text sits ${left.toFixed(1)} px from the left ` +
                    `and ${right.toFixed(1)} px from the right inner border of "${block.box}"`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
    });
    assert.ok(measuredSites.has(SITES[0].name), 'the address picker empty state was measured');
    assert.deepEqual(
      tooClose,
      [],
      `empty state text keeps ${SIDE_ROOM} px from its box's inner border on both sides`
    );
  }
);
