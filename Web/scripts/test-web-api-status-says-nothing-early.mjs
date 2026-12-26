import assert from 'node:assert/strict';
import { heldStatus, openIntegrations, openWizard } from './integration-sign-in-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { managementCard } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * The Steam card of Integrations and the API key step of setup. While the first read of the Web
 * API's status is out they do not say that it failed, and a read that fails is still named. In the
 * built app. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const UNREAD = 'errors.integration.statusUnavailable';
const FIELD = 'input[type="password"]';

/**
 * Each place: how it opens, the part of the page it is, what it draws while the read is out, and
 * what it says after a read that failed with each status.
 */
const PLACES = {
  'the Steam card of Integrations': {
    open: openIntegrations,
    part: ({ page }) => managementCard(page, 'management.sections.integrations.steamCard.title'),
    drawn: (card) => card.getByText(t('management.steamWebApi.checkingStatus'), { exact: true }),
    // A refused read has no box of its own in the card, so only the sentence tells of it.
    failures: { 500: 'management.steamWebApi.loadError', 401: UNREAD }
  },
  'the API key step of setup': {
    open: (browser, width, own) => openWizard(browser, width, own, 'steam-api-key', FIELD),
    part: ({ dialog }) => dialog,
    drawn: (dialog) => dialog.locator(FIELD),
    failures: { 500: UNREAD, 401: UNREAD }
  }
};

for (const [name, { open, part, drawn, failures }] of Object.entries(PLACES))
  browserTest(`${name} names no failed check before its first read ends`, async (browser) => {
    const wrong = [];
    for (const width of [1440, 390])
      for (const [status, failure] of Object.entries(failures)) {
        const read = deferred();
        const opened = await open(browser, width, {
          'GET /api/steam-api-keys/status': heldStatus(read, 'fails', Number(status))
        });
        try {
          const place = part(opened);
          await drawn(place).waitFor();
          await opened.page.evaluate(settle);
          if (await place.getByText(t(UNREAD)).count())
            wrong.push(`${width} px: says "${t(UNREAD)}" while the read is out`);
          read.resolve();
          await place
            .getByText(t(failure))
            .first()
            .waitFor({ timeout: 5000 })
            .catch(() =>
              wrong.push(`${width} px: does not name a read that failed with ${status}`)
            );
        } finally {
          read.resolve();
          await opened.context.close();
        }
      }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });
