import assert from 'node:assert/strict';
import { CARD as DOWNLOADS_CARD } from './downloads-demo.mjs';
import { iso, runningEvent, snapshot } from './live-refetch-harness.mjs';
import { LIVE, whileRunning } from './loading-pieces-harness.mjs';
import { themesPage, VIEWS } from './retry-card.mjs';
import { themeServer, themeToml } from './stored-theme-files.mjs';
import {
  answers,
  detail,
  GUEST,
  onPhones,
  openClients,
  pickRow,
  readCutText,
  SIGNED_OUT
} from './tab-page.mjs';
import { browserTest, server, settle } from './transpile-module.mjs';

// Places of the built app (run `npm run build` first) where a phone has little room for words
// somebody else chose or for a switch, at 320 and 390 px, in English and Chinese: the two switches
// on the cards of the Dashboard while an event runs, the name of a theme beside its icon, the button
// of a sign-in service with a longer name, and the button that looks up the name typed for a client.
// Each check reads where the words and buttons are drawn, not how they are laid out. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const READ = 'data-read-text';

/**
 * Runs in the page: marks `group`, a switch, with `mark` and says which of its buttons reach past its
 * frame, and whether it comes closer to the right side of the card `card` (a selector) than to the
 * left one.
 */
const switchPastItsPlace = (group, { card, mark }) => {
  group.setAttribute(mark, '');
  const frame = group.getBoundingClientRect();
  const around = group.closest(card).getBoundingClientRect();
  const outside = [...group.querySelectorAll('[role="radio"]')].flatMap((button) => {
    const { left, right } = button.getBoundingClientRect();
    const past = Math.max(right - frame.right, frame.left - left);
    return past > 1
      ? [`the button "${button.textContent}" reaches ${past.toFixed(1)} px past the switch's frame`]
      : [];
  });
  const sticksOut = frame.left - around.left - (around.right - frame.right);
  return sticksOut > 1
    ? [
        ...outside,
        `the switch sticks out ${sticksOut.toFixed(1)} px to the right of its card's rows`
      ]
    : outside;
};

const activeUntilUtc = iso(3600);
const SWITCHES = {
  'Bandwidth and Compare Events': {
    card: '.widget-card',
    words: ['widgets.bandwidthTrend.title', 'widgets.eventCompare.title']
  },
  'Recent and Active': {
    card: DOWNLOADS_CARD,
    words: ['dashboard.downloadsPanel.recent', 'dashboard.downloadsPanel.active']
  }
};

for (const [name, { card, words }] of Object.entries(SWITCHES))
  browserTest(`while an event runs the switch between ${name} keeps its place`, (browser) =>
    onPhones(browser, {
      target: {
        stored: LIVE,
        route: server({
          ...whileRunning([runningEvent]),
          '/api/speeds/current': snapshot({ activeUntilUtc })
        }),
        tab: 'dashboard',
        shown: `.event-frame-wrapper ${DOWNLOADS_CARD} .rdl-row`
      },
      read: async (page, translate) => {
        const [first, second] = words.map((key) => translate(key));
        const group = page
          .locator(card)
          .getByRole('radiogroup')
          .filter({ hasText: first })
          .filter({ hasText: second });
        const problems = [];
        for (const word of [first, second]) {
          const button = group.getByRole('radio').filter({ hasText: word });
          await button.click();
          await page.evaluate(settle);
          assert.equal(await button.getAttribute('aria-checked'), 'true', `"${word}" is picked`);
          const outside = await group.evaluate(switchPastItsPlace, { card, mark: READ });
          const { cut } = await page.evaluate(readCutText, {
            within: `[${READ}]`,
            frame: '[role="radio"]',
            whole: true,
            everySide: true
          });
          problems.push(...[...outside, ...cut].map((problem) => `"${word}" picked: ${problem}`));
        }
        return problems;
      }
    })
  );

const LONG_THEME = 'long-night-of-the-winter-harbor-championship';

/**
 * Runs in the page: marks the card of the theme whose name `name` holds (the nearest box around it
 * with a border) with `mark`, and says how far the part of the name that shows reaches over the icon
 * beside it, and how wide that icon is.
 */
const nameOverIcon = (name, { mark }) => {
  let card = name;
  while (parseFloat(globalThis.getComputedStyle(card).borderRightWidth) === 0) {
    card = card.parentElement;
  }
  card.setAttribute(mark, '');
  const range = globalThis.document.createRange();
  range.selectNodeContents(name);
  const text = range.getBoundingClientRect();
  let { right } = text;
  for (let box = name; box !== card; box = box.parentElement) {
    if (globalThis.getComputedStyle(box).overflowX === 'visible') continue;
    right = Math.min(right, box.getBoundingClientRect().right);
  }
  const icon = card.querySelector('svg').getBoundingClientRect();
  const beside = icon.top < text.bottom && icon.bottom > text.top;
  return { over: beside ? right - icon.left : 0, iconWidth: icon.width };
};

const community = VIEWS['Community Themes'];
const communityRest = themesPage(LONG_THEME);
/** The two lists of themes in Management > Themes: what answers the page and how the list opens. */
const THEME_LISTS = {
  community: {
    route: (route) =>
      route.request().url() === community.url
        ? route.fulfill(community.works)
        : communityRest(route),
    open: (page, translate) =>
      page
        .getByText(translate('management.themes.community.title'), { exact: true })
        .first()
        .click()
  },
  installed: { route: themeServer({ night: themeToml('night', LONG_THEME) }).route }
};

for (const [list, { route, open }] of Object.entries(THEME_LISTS))
  browserTest(
    `a long name of a theme in the ${list} list ends before its icon and inside its card`,
    (browser) =>
      onPhones(browser, {
        target: { stored: community.stored, route, tab: 'management', shown: '#tab-preferences' },
        read: async (page, translate) => {
          await open?.(page, translate);
          const name = page.getByText(LONG_THEME, { exact: true }).locator('visible=true').first();
          await name.waitFor();
          await page.evaluate(settle);
          const { over, iconWidth } = await name.evaluate(nameOverIcon, { mark: READ });
          assert.ok(iconWidth > 0, 'the theme draws its icon');
          const { cut } = await page.evaluate(readCutText, {
            within: `[${READ}]`,
            frame: `[${READ}]`,
            everySide: true
          });
          return over > 0 ? [...cut, `the name runs ${over.toFixed(1)} px over the icon`] : cut;
        }
      })
  );

/** Every word of `button` that is hidden or drawn past a side of the button or of a box `around` names. */
const wordsPastButton = async (page, button, around = 'button') => {
  await button.evaluate((element, mark) => {
    globalThis.document.querySelector(`[${mark}]`)?.removeAttribute(mark);
    element.setAttribute(mark, '');
  }, READ);
  const { cut } = await page.evaluate(readCutText, {
    within: `[${READ}]`,
    frame: `button, ${around}`,
    everySide: true,
    boxless: true
  });
  return cut;
};

/** Two names of a person's own sign-in service; the server takes up to 80 letters. */
const SERVICES = [
  'Our Company Sign-in Service',
  'Harbor Gaming Association Members and Volunteers of the Winter Tournament Login'
];

for (const [place, visitor, tab] of [
  ['the sign-in page', SIGNED_OUT, 'dashboard'],
  ['the guest sign-in tab', GUEST, 'authenticate']
])
  browserTest(`on ${place} the words of a sign-in button stay inside the button`, (browser) => {
    const stub = answers();
    stub['/api/auth/status'] = {
      ...stub['/api/auth/status'],
      ...visitor,
      accountMode: 'oidc',
      loginServices: SERVICES.map((displayName, index) => ({
        id: `service-${index}`,
        kind: 'customOidc',
        displayName,
        environmentFields: []
      }))
    };
    return onPhones(browser, {
      target: { route: server(stub), tab, shown: `button:has-text("${SERVICES[0]}")` },
      read: async (page, translate) => {
        const problems = [];
        for (const name of SERVICES) {
          const label = translate('accessSetup.signInSso', { name });
          const button = page.getByRole('button', { name: label, exact: true });
          problems.push(...(await wordsPastButton(page, button)));
        }
        return problems;
      }
    });
  });

browserTest('the button that looks a typed name up stays inside its pane', (browser) =>
  onPhones(browser, {
    open: openClients,
    target: { stored: { 'management-active-section': 'clients' }, route: server(answers()) },
    read: async (page, translate) => {
      const hostname = 'living-room-pc.home.lan';
      await pickRow(page, translate, 'uitest-desk');
      const add = detail(page).getByRole('button', {
        name: translate('management.sections.clients.pane.addAddresses'),
        exact: true
      });
      if ((await add.getAttribute('aria-expanded')) !== 'true') await add.click();
      const search = translate('modals.clientGroup.placeholders.searchAddresses');
      await detail(page).getByRole('textbox', { name: search }).fill(hostname);
      const label = translate('modals.clientGroup.actions.lookUpHostname', { hostname });
      const button = detail(page).getByRole('button', { name: label, exact: true });
      await button.waitFor();
      await page.evaluate(settle);
      return wordsPastButton(page, button, '.split-view-detail');
    }
  })
);
