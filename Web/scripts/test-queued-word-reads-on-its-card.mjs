import { checkContrast } from './contrast.mjs';
import { themeAnswers } from './live-refetch-harness.mjs';
import { browserTest, operationRunRow, server, translator } from './transpile-module.mjs';

// The card of a job that waits for its turn, in the notification bar of the built app (run
// `npm run build` first): every text on it, the word "Queued" too, stands out from the card by 4.5
// to 1 or more in each built-in look, on a wide window and on a phone. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const t = translator('en');

/** The two ways a job waits: behind another job, and behind the reading of the logs. */
const WAITING = {
  'behind another job': { status: 'queued', blockedByName: 'Game Cache Removal (Portal 2)' },
  'behind the reading of the logs': { status: 'running', waitingForLogLock: true }
};

for (const [behind, waits] of Object.entries(WAITING))
  browserTest(`the card of a job that waits ${behind} reads`, (browser) => {
    const run = operationRunRow('removal', {
      operationType: 'serviceRemoval',
      name: 'Service Cache Removal (wsus)',
      target: 'wsus',
      message: 'signalr.serviceRemove.starting.default',
      ...waits
    });
    return checkContrast(browser, {
      themes: ['dark-default', 'graphite', 'light-default'],
      target: (theme) => ({
        route: server(
          themeAnswers(theme, { '/api/operations/runs': { runs: [run], revision: 999 } })
        ),
        tab: 'dashboard',
        shown: '.notification-card'
      }),
      scope: (page) => page.locator('.notification-card'),
      texts: [t('status.words.queued')]
    });
  });
