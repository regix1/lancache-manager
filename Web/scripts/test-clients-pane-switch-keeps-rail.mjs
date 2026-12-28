import assert from 'node:assert/strict';
import test from 'node:test';
import {
  LIVING_ROOM,
  listRow,
  openClients,
  pickRow,
  waitFor,
  watchPick,
  withLivingRoom
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, at
// 1440 by 900, on Management > Clients, and picks one tall client pane after another. A pick swaps
// only the detail: the scroller stays mounted so its rail never blinks, the new pick opens at its
// top, and nothing outside the detail moves. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const translate = translator('en');
const DESK = 'uitest-desk';
const VIEWPORT = '.split-view-detail .split-view-detail-scroll > .csb-viewport';

const twoClients = () => {
  const stub = withLivingRoom();
  const [desk, livingRoom] = stub['/api/client-groups'];
  stub['/api/client-groups'] = [
    { ...desk, memberIps: ['192.168.1.30', '192.168.1.31'] },
    livingRoom
  ];
  // Addresses that hold different modes open their per-address settings, so each pane is tall
  // enough to overflow and its rail is meant to show.
  stub['/api/stats/exclusions'].rules = [
    { ip: '', mode: 'exclude', traffic: 'prefill', services: [] },
    { ip: '192.168.1.30', mode: 'hide', traffic: 'all', services: [] },
    { ip: '192.168.1.31', mode: 'exclude', traffic: 'all', services: [] },
    { ip: '192.168.1.20', mode: 'hide', traffic: 'all', services: [] },
    { ip: '192.168.1.21', mode: 'exclude', traffic: 'all', services: [] }
  ];
  return stub;
};

test(
  'picking another client keeps the detail rail drawn, opens the pick at its top, and moves nothing outside the detail',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openClients(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(twoClients()),
        fixedClock: true
      });
      try {
        const wrong = [];
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'viewport width');
        await pickRow(page, translate, DESK);
        for (const nickname of [LIVING_ROOM, DESK]) {
          // The pane on screen is scrolled to its end, so the next pick has to bring it back.
          const shown = await page.evaluate((selector) => {
            const viewport = globalThis.document.querySelector(selector);
            const overflows = viewport.scrollHeight > viewport.clientHeight + 1;
            viewport.scrollTop = viewport.scrollHeight;
            return {
              overflows,
              scrollTop: viewport.scrollTop,
              scrollHeight: viewport.scrollHeight,
              clientHeight: viewport.clientHeight
            };
          }, VIEWPORT);
          if (!shown.overflows || shown.scrollTop === 0) {
            wrong.push(
              `the pane before ${nickname} does not scroll: scrollHeight ${shown.scrollHeight}, ` +
                `clientHeight ${shown.clientHeight}`
            );
          }
          await page.evaluate(watchPick);
          await listRow(page, nickname).click();
          await waitFor(
            () => page.evaluate(() => globalThis.pickWatch.finished),
            `the samples after ${nickname} did not finish`
          );
          const watch = await page.evaluate(() => globalThis.pickWatch);
          if (!watch.finished) wrong.push(`the samples after ${nickname} did not finish`);
          if (watch.railFrames === 0 || watch.railMin <= 0) {
            wrong.push(
              `picking ${nickname}, the rail's opacity fell to ${watch.railMin} ` +
                `over ${watch.railFrames} frames`
            );
          }
          for (const move of watch.moved) wrong.push(`picking ${nickname} moved ${move}`);
          if (watch.appeared > 0 || watch.disappeared > 0) {
            wrong.push(
              `picking ${nickname}, ${watch.appeared} elements outside the detail appeared and ` +
                `${watch.disappeared} disappeared`
            );
          }
          await page.evaluate(settle);
          const scrollTop = await page.evaluate(
            (selector) => globalThis.document.querySelector(selector).scrollTop,
            VIEWPORT
          );
          if (scrollTop !== 0) wrong.push(`${nickname} opened scrolled to ${scrollTop}`);
        }
        assert.deepEqual(
          wrong,
          [],
          'a client pick blinked the rail, opened below its top, or moved something outside the detail'
        );
      } finally {
        await context.close();
      }
    })
);
