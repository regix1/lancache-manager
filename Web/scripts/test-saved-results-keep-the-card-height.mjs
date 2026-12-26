import assert from 'node:assert/strict';
import { FREE, KEY_STATUS, openWizard, SAVED } from './integration-sign-in-page.mjs';
import { cachedCorruptionScan } from './live-refetch-harness.mjs';
import { checkLoadingHeights, corruptionCard, integrationCard } from './retry-card.mjs';
import { answerGet, answers, expandAll, managementCard } from './tab-page.mjs';
import { browserTest, translator } from './transpile-module.mjs';

/**
 * The Corruption card with a saved scan, and the Steam card with a signed-in account and with a
 * working Web API, are as high while their read is out as when it is answered, so nothing below
 * them jumps. The check mark of the wizard's depot step keeps its width beside a text that wraps.
 * In the built app. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const KEY_READ = '/api/steam-api-keys/status';

/** The Corruption card, whose saved scan found one bad chunk for each of `services`. */
const savedScanOf = (services) => ({
  ...corruptionCard,
  answer: {
    json: {
      ...cachedCorruptionScan(services.length),
      corruptionCounts: Object.fromEntries(services.map((service) => [service, 1])),
      totalServicesWithCorruption: services.length
    }
  },
  arrived: (page) =>
    managementCard(page, 'management.corruption.title').getByText(
      t('common.resultsFromPreviousScan')
    )
});

/** The open Steam card of Integrations while `url` is read, which `json` then answers. */
const steamCard = (url, route, json, arrived) => ({
  ...integrationCard('management.sections.integrations.steamCard.title', url, route, json, arrived),
  prepare: expandAll
});

/**
 * The Steam card whose account read answers `status`, which turns on the button `label`. The Web
 * API's read is never answered, so its half of the card stays as it is.
 */
const accountRead = (status, label) =>
  steamCard(
    '/api/steam-auth/status',
    answerGet(KEY_READ, () => undefined),
    status,
    (card) => card.getByRole('button', { name: t(label), exact: true, disabled: false })
  );

const webApiRead = (route) =>
  steamCard(KEY_READ, route, KEY_STATUS, (card) =>
    card.getByText(t('management.steamWebApi.lastChecked'))
  );

const withoutSignIn = () => {
  const stub = answers();
  const status = { ...stub['/api/auth/status'], authenticationEnabled: false };
  return { ...stub, '/api/auth/status': status };
};

/** Each card by name, with `widths` when other widths than the usual ones count. */
const CARDS = {
  'the Corruption card with a saved scan that found nothing': savedScanOf([]),
  // As many services as the card draws loading rows. On a phone the texts of a row decide its height.
  'the Corruption card with a saved scan of four services': {
    ...savedScanOf(['steam', 'epic', 'riot', 'blizzard']),
    widths: [1440, 768]
  },
  'the Steam card of a signed-in account': accountRead(SAVED, 'management.steamAuth.logout'),
  'the Steam card without an account': accountRead(FREE, 'management.steamAuth.accountLogin'),
  'the Steam card with a working Web API': webApiRead(answers()),
  'the Steam card with a working Web API, with authentication off': webApiRead(withoutSignIn())
};

checkLoadingHeights(CARDS, [1440, 390, 320]);

browserTest('at 320 px the check mark of the depot step keeps its width', async (browser) => {
  const { context, page, button } = await openWizard(
    browser,
    320,
    { 'POST /api/depots/import': (route) => route.fulfill({ json: {} }) },
    'depot-init',
    `text="${t('initialization.depotInit.precreated')}"`
  );
  try {
    assert.equal(await page.evaluate(() => globalThis.innerWidth), 320);
    await button('initialization.depotInit.download').click();
    // The step moves on after 1.5 s, so the mark is measured in the moment its text is found.
    const mark = await page
      .getByText(t('initialization.depotInit.mappingsImportedSuccess'), { exact: true })
      .evaluate((text) => {
        const { width, height } = text.parentElement.querySelector('svg').getBoundingClientRect();
        return { width, height };
      });
    assert.ok(
      mark.width > mark.height - 0.1,
      `the check mark is ${mark.width} px wide and ${mark.height} px high`
    );
  } finally {
    await context.close();
  }
});
