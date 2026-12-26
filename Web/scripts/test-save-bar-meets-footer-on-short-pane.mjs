import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openClients, openTab, openUsers, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked. On a
// phone, a pane shorter than the screen still ends its split card, and its Save bar, as far above
// the footer as a long pane does. On wider screens, and on the phone pages without a split card,
// every box stays where it was before that rule. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const translate = translator('en');
const CLIENTS = { stored: { 'management-active-section': 'clients' } };
const PREFILL_TRAFFIC = translate('management.sections.clients.list.prefillTraffic');
const HOSTNAME_LOOKUP = translate('management.sections.clients.list.hostnameLookup');
const GUEST_ACCESS = translate('activeSessions.access.title');
const SIGN_IN = translate('user.panes.list.signIn');
// How far a long pane's card, and its Save bar, end above the footer on a phone.
const PHONE_GAP = 25;

/**
 * Runs in the page. Page-coordinate boxes `[left, top, width, height]`, rounded, of the visible
 * split card and Save bar, of main, the content area and the footer, plus where the card's inner
 * bottom edge and the bar's bottom edge sit above the footer's top.
 */
const pageBoxes = () => {
  const document = globalThis.document;
  const shown = (selector) =>
    [...document.querySelectorAll(selector)].find((element) => element.getClientRects().length > 0);
  const box = (element) => {
    if (!element) return null;
    const rect = element.getBoundingClientRect();
    return [rect.left, rect.top + globalThis.scrollY, rect.width, rect.height].map(Math.round);
  };
  const card = shown('.split-view-card');
  const bar = shown('.split-view-detail .save-bar');
  const footerTop = document.querySelector('footer').getBoundingClientRect().top;
  const cardFoot = card
    ? card.getBoundingClientRect().bottom -
      parseFloat(globalThis.getComputedStyle(card).borderBottomWidth)
    : null;
  const toTenths = (value) => Math.round(value * 10) / 10;
  return {
    width: globalThis.innerWidth,
    card: box(card),
    bar: box(bar),
    main: box(document.querySelector('main')),
    content: box(document.querySelector('.app-content-area')),
    footer: box(document.querySelector('footer')),
    scrollHeight: document.documentElement.scrollHeight,
    cardGap: card ? toTenths(footerTop - cardFoot) : null,
    barGap: bar ? toTenths(footerTop - bar.getBoundingClientRect().bottom) : null,
    barOnFoot: card && bar ? toTenths(cardFoot - bar.getBoundingClientRect().bottom) : null
  };
};

/** Opens a page at `width` by `height`, picks `pick` when given, and measures it. */
const measure = async (browser, { open, width, height, options = {}, pick }) => {
  const { context, page } = await open(browser, {
    width,
    language: 'en',
    route: server(answers()),
    ...options
  });
  try {
    await page.setViewportSize({ width, height });
    await page.evaluate(settle);
    if (pick) await pickRow(page, translate, pick);
    await page.evaluate(settle);
    return await page.evaluate(pageBoxes);
  } finally {
    await context.close();
  }
};

const openOn = (tab, shown) => (browser, options) => openTab(browser, { ...options, tab, shown });

test(
  'on a phone a short pane ends its card and Save bar as far above the footer as a long pane',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const misses = [];
      const cases = [
        {
          name: 'Hostname lookup at 430x932',
          open: openClients,
          options: CLIENTS,
          width: 430,
          height: 932,
          pick: HOSTNAME_LOOKUP
        },
        { name: 'Sign-in at 390x844', open: openUsers, width: 390, height: 844, pick: SIGN_IN }
      ];
      for (const shape of cases) {
        const shown = await measure(browser, shape);
        assert.equal(shown.width, shape.width, `${shape.name}: viewport width`);
        if (Math.abs(shown.cardGap - PHONE_GAP) > 0.5) {
          misses.push(`${shape.name}: the card ends ${shown.cardGap}px above the footer`);
        }
        if (shown.barGap !== null && Math.abs(shown.barGap - PHONE_GAP) > 0.5) {
          misses.push(`${shape.name}: the Save bar ends ${shown.barGap}px above the footer`);
        }
      }
      assert.deepEqual(misses, [], 'a short phone pane leaves a gap above the footer');
    })
);

test(
  'wide screens and the phone pages without a split card keep every box',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // Measured on the build before the phone rule, the two phone pages again since their failed
      // load keeps the height of a loaded card and the toolbar; page coordinates [left, top, width, height].
      const kept = [
        {
          name: 'Clients Prefill traffic at 1440x900',
          shape: { open: openClients, options: CLIENTS, width: 1440, height: 900 },
          pick: PREFILL_TRAFFIC,
          card: [91, 249, 1248, 630],
          bar: [612, 805, 726, 73]
        },
        {
          name: 'Clients Hostname lookup at 1440x900',
          shape: { open: openClients, options: CLIENTS, width: 1440, height: 900 },
          pick: HOSTNAME_LOOKUP,
          card: [91, 249, 1248, 630],
          bar: [612, 805, 726, 73]
        },
        {
          name: 'Users Guest access at 1440x900',
          shape: { open: openUsers, width: 1440, height: 900 },
          pick: GUEST_ACCESS,
          card: [91, 138, 1248, 750],
          bar: [612, 814, 726, 73]
        },
        {
          name: 'Users Sign-in at 1440x900',
          shape: { open: openUsers, width: 1440, height: 900 },
          pick: SIGN_IN,
          card: [91, 138, 1248, 750],
          bar: null
        },
        {
          name: 'Clients Prefill traffic at 1280x800',
          shape: { open: openClients, options: CLIENTS, width: 1280, height: 800 },
          pick: PREFILL_TRAFFIC,
          card: [16, 249, 1238, 530],
          bar: [533, 705, 720, 73]
        },
        {
          name: 'Clients Hostname lookup at 1280x800',
          shape: { open: openClients, options: CLIENTS, width: 1280, height: 800 },
          pick: HOSTNAME_LOOKUP,
          card: [16, 249, 1238, 530],
          bar: [533, 705, 720, 73]
        },
        {
          name: 'Users Guest access at 1280x800',
          shape: { open: openUsers, width: 1280, height: 800 },
          pick: GUEST_ACCESS,
          card: [16, 138, 1238, 650],
          bar: [533, 714, 720, 73]
        },
        {
          name: 'Users Sign-in at 1280x800',
          shape: { open: openUsers, width: 1280, height: 800 },
          pick: SIGN_IN,
          card: [16, 138, 1238, 650],
          bar: null
        },
        // Measured in its failed-load state, where every card keeps the height it had while loading,
        // the row of its range chip included: 838px for Service Analytics, which loads at the height
        // of five services, 498px for Peak Usage Hours, which loads at the height of its loaded chart,
        // and 398px for Cache Growth in the Live range.
        {
          name: 'Dashboard at 390x844',
          shape: { open: openOn('dashboard', 'main'), width: 390, height: 844 },
          main: [0, 114, 390, 5445],
          content: [16, 138, 358, 5397],
          footer: [0, 5559, 390, 53],
          scrollHeight: 5612
        },
        {
          name: 'Downloads at 390x844',
          shape: { open: openOn('downloads', '.downloads-header'), width: 390, height: 844 },
          main: [0, 114, 390, 677],
          content: [16, 138, 358, 623],
          footer: [0, 791, 390, 53],
          scrollHeight: 844
        },
        {
          name: 'Prefill at 390x844',
          shape: { open: openOn('prefill', 'main .container'), width: 390, height: 844 },
          main: [0, 114, 390, 677],
          content: [16, 138, 358, 121],
          footer: [0, 791, 390, 53],
          scrollHeight: 844
        }
      ];
      const misses = [];
      for (const { name, shape, pick, ...before } of kept) {
        const shown = await measure(browser, { ...shape, pick });
        assert.equal(shown.width, shape.width, `${name}: viewport width`);
        for (const [part, value] of Object.entries(before)) {
          if (JSON.stringify(shown[part]) !== JSON.stringify(value)) {
            misses.push(
              `${name}: ${part} ${JSON.stringify(value)} is now ${JSON.stringify(shown[part])}`
            );
          }
        }
        if (pick === HOSTNAME_LOOKUP && shape.width === 1440 && Math.abs(shown.barOnFoot) > 0.5) {
          misses.push(`${name}: the card ends ${shown.barOnFoot}px below its Save bar`);
        }
      }
      assert.deepEqual(misses, [], 'a box moved that the phone rule must leave alone');
    })
);
