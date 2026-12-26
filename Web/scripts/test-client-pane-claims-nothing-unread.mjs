import assert from 'node:assert/strict';
import { rule } from './clients-page.mjs';
import { addNickname, pickAnswers, PICKED } from './clients-new-nickname.mjs';
import { lateServer, listRow, openClients, pickRow } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * Management > Clients of the built app when one read fails, or is still out, while the others
 * answer: the open pane and the list make no claim about addresses or names that nobody read. Each
 * case takes the same steps on a server that answers every read, where the page does say it. Needs a
 * build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const KNOWN = '/api/stats/clients';
const HOSTNAMES = '/api/clients/hostnames';
const RULES = '/api/stats/exclusions';
const EMPTY = 'modals.clientGroup.emptyStates';
const MESSAGES = 'modals.clientGroup.messages';
const DETAIL = '.split-view-detail';
/** An address no answer names. */
const TYPED = '192.168.1.77';

const everyRead = pickAnswers();
const [deskRow] = everyRead[KNOWN];

/** Opens the pane of a new nickname and waits for its search box. */
const newNickname = async (page) => {
  await addNickname(page);
  await searchBox(page).waitFor();
};
const searchBox = (page) =>
  page.getByRole('textbox', { name: t('modals.clientGroup.placeholders.searchAddresses') });
/** Types `text` into the picker's search box, then presses each of `keys`; the first one filters at once. */
const search =
  (text, ...keys) =>
  async (page) => {
    await newNickname(page);
    await searchBox(page).fill(text);
    for (const key of keys) {
      await page.keyboard.press(key);
      await page.evaluate(settle);
    }
  };

/** What `part` of the page says, in small letters, after `steps` on a page answered by `route`. */
const textAfter = async (browser, route, steps, part) => {
  const { context, page } = await openClients(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route
  });
  try {
    await steps(page);
    await page.evaluate(settle);
    return (await page.locator(part).innerText()).toLowerCase();
  } finally {
    await context.close();
  }
};

/** Fails when `part` says the text of `key` on `unread`, or does not say it on `answered`. */
const claimsOnlyWhenRead = async (browser, { key, steps, part = DETAIL, answered, unread }) => {
  const claim = t(key);
  const known = await textAfter(browser, server(answered), steps, part);
  assert.ok(known.includes(claim.toLowerCase()), `all reads answered, no "${claim}": ${known}`);
  const text = await textAfter(browser, unread, steps, part);
  assert.ok(!text.includes(claim.toLowerCase()), `${part} says "${claim}" of what was not read`);
};

/** Each claim about addresses: its text, the steps to it, and the answers of the other reads. */
const ADDRESS_CLAIMS = {
  'every address has a nickname': {
    key: `${EMPTY}.everyAddressNamed`,
    steps: newNickname,
    answered: { ...everyRead, [KNOWN]: [deskRow] }
  },
  'no address has downloaded anything': {
    key: `${EMPTY}.noAddressesYet`,
    steps: newNickname,
    answered: { ...everyRead, [KNOWN]: [], '/api/client-groups': [] }
  },
  'no address matches a search': {
    key: `${EMPTY}.noAddressMatches`,
    steps: search('zz', 'Enter'),
    // Its rule names an address that no nickname holds, so the picker has one to offer.
    answered: {
      ...everyRead,
      [RULES]: { ...everyRead[RULES], rules: [rule(PICKED[0], 'exclude')] }
    }
  },
  'a typed address was not seen on the network': {
    key: `${MESSAGES}.notSeenOnNetwork`,
    steps: search(TYPED, 'ArrowDown'),
    answered: everyRead
  },
  'a picked address was not seen': {
    key: `${MESSAGES}.notSeenYet`,
    steps: search(TYPED, 'ArrowDown', 'Enter'),
    answered: everyRead
  }
};

for (const [name, view] of Object.entries(ADDRESS_CLAIMS))
  browserTest(`after the client addresses failed, no pane says that ${name}`, (browser) =>
    claimsOnlyWhenRead(browser, {
      ...view,
      unread: lateServer(view.answered, KNOWN, { mode: 'fail' })
    })
  );

/** The routes on which the names of the addresses are not read: the read fails, or stays out. */
const UNREAD_NAMES = {
  'while the names are read': (route) =>
    new URL(route.request().url()).pathname === HOSTNAMES ? undefined : server(everyRead)(route),
  'after the names failed': lateServer(everyRead, HOSTNAMES, { mode: 'fail' })
};

/** The two places that say an address has no name, and the steps that draw it there. */
const NO_NAME = {
  'the pane of an address does not say it has no name': {
    steps: (page) => pickRow(page, t, PICKED[0])
  },
  'no row of the list says that an address has no name': {
    steps: (page) => listRow(page, PICKED[0]).waitFor(),
    part: '.split-view-list .list-rows--items'
  }
};

for (const [when, unread] of Object.entries(UNREAD_NAMES))
  for (const [name, view] of Object.entries(NO_NAME))
    browserTest(`${when}, ${name}`, (browser) =>
      claimsOnlyWhenRead(browser, {
        ...view,
        key: 'management.sections.clients.list.noName',
        answered: everyRead,
        unread
      })
    );
