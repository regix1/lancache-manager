import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openStorage } from './tab-page.mjs';
import { builtAppOrigin, server, settle, withBrowser } from './transpile-module.mjs';

// Management > Storage of the built app (run `npm run build` first) after a setup that skipped log
// processing. The first log processing then finishes, and the app reads the setup status again,
// which now says logs were processed. The open page stays the same page: it keeps its elements,
// so an open section, a typed value or a running count stays. Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 60000 };
const PAGE = '.management-content';

test(
  'the open Management page keeps its elements when the first log processing finishes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const answers = makeStub();
      answers['/api/system/setup'] = { ...answers['/api/system/setup'], hasProcessedLogs: false };
      const { context, page, hub } = await openStorage(browser, {
        width: 1440,
        route: server(answers),
        shown: PAGE
      });
      try {
        await hub.handshakesReach(1);
        const content = await page.locator(PAGE).first().elementHandle();
        assert.equal(
          await content.evaluate((node) => node.isConnected),
          true,
          'the Management page is shown before log processing finishes'
        );

        answers['/api/system/setup'] = { ...answers['/api/system/setup'], hasProcessedLogs: true };
        const setupRead = page.waitForRequest(`${builtAppOrigin}/api/system/setup`);
        const depotRead = page.waitForRequest(`${builtAppOrigin}/api/depots/status`);
        hub.send('LogProcessingComplete', {
          operationId: 'op-first-logs',
          success: true,
          message: '',
          canceled: false
        });
        await setupRead;
        await depotRead;
        await page.locator(PAGE).first().waitFor({ state: 'visible' });
        await page.evaluate(settle);
        assert.equal(
          await content.evaluate((node) => node.isConnected),
          true,
          'when log processing finished, the Management page was replaced by new elements'
        );
      } finally {
        await context.close();
      }
    })
);
