import assert from 'node:assert/strict';
import { answers, openClients } from './tab-page.mjs';
import { settle, translator } from './transpile-module.mjs';

// Management > Clients in the built app with two unnamed addresses checked and named with the
// list's foot button, which opens a new nickname's pane holding both addresses.

const translate = translator('en');

export const PICKED = ['192.168.1.60', 'fd00::1a2b'];

export const nameSelected = translate('management.sections.clients.nameSelected', {
  count: PICKED.length
});

/** `answers` plus the two unnamed addresses in `PICKED` beside the one address of `DESK`. */
export const pickAnswers = () => {
  const base = answers();
  const at = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();
  return {
    ...base,
    '/api/stats/clients': ['192.168.1.30', ...PICKED].map((clientIp, index) => ({
      clientIp,
      totalCacheHitBytes: (10 - index) * 1024 ** 3,
      totalCacheMissBytes: (index + 1) * 1024 ** 3,
      totalBytes: 11 * 1024 ** 3,
      cacheHitPercent: 80,
      totalDownloads: 10 + index,
      lastActivityUtc: at(-3600 * (index + 1)),
      isGrouped: false
    })),
    '/api/clients/hostnames': {
      enabled: true,
      hostnames: {},
      reason: 'noRecords',
      settings: { resolver: null, guestAccess: false, routerLookup: true, dockerLookup: true }
    }
  };
};

/** Runs in the page. Which of `addresses` the list draws checked, and what its foot button says. */
export const listState = (addresses) => {
  const document = globalThis.document;
  const checked = addresses.filter((address) =>
    [...document.querySelectorAll('.split-view input[type="checkbox"]')].some(
      (box) => box.getAttribute('aria-label')?.endsWith(address) && box.checked
    )
  );
  return {
    checked,
    foot: document.querySelector('.split-view-list-foot button').textContent.trim()
  };
};

/**
 * Opens Management > Clients at 1440 wide answered by `route`, checks both `PICKED` addresses,
 * clicks "Name 2 selected", and waits for the new-nickname pane that lists both. The caller closes
 * the returned context.
 */
export const openNewNickname = async (browser, route) => {
  const opened = await openClients(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route
  });
  const { page } = opened;
  assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'the page opens 1440 wide');
  for (const address of PICKED) {
    await page
      .getByRole('checkbox', {
        name: translate('management.sections.clients.list.selectAddress', { address }),
        exact: true
      })
      .check();
  }
  await page.evaluate(settle);
  assert.deepEqual(
    await page.evaluate(listState, PICKED),
    { checked: PICKED, foot: nameSelected },
    'the list draws both addresses checked before the click'
  );
  await page
    .locator('.split-view-list-foot')
    .getByRole('button', { name: nameSelected, exact: true })
    .click();
  await page.evaluate(settle);
  const detail = page.locator('.split-view-detail');
  await detail
    .getByText(translate('management.sections.clients.pane.newNickname'), { exact: true })
    .first()
    .waitFor();
  const paneText = await detail.innerText();
  assert.deepEqual(
    PICKED.filter((address) => !paneText.includes(address)),
    [],
    'the new-nickname pane lists both picked addresses'
  );
  return opened;
};
