import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import {
  EPIC,
  HELD_STATUS,
  pass,
  refusedMapping,
  refusedSteam,
  SHOWN_MS,
  XBOX
} from './refused-sign-in.mjs';
import { settle } from './sign-in-ending.mjs';

/**
 * A sign-in to the app's own Steam, Epic or Xbox login is refused because that login is signing out,
 * and the page says to wait a moment. The status names the sign-out while it runs, so the text stays
 * until a status no longer does. When the sign-out was over before the page could read it, the text
 * leaves within the few seconds the click needs to be read.
 */

const SIGNING_OUT = 'errors.integration.releaseInProgress';
const SIGNING_OUT_STATUS = { ...HELD_STATUS, ownershipReason: 'release-in-progress' };

const SIGN_INS = {
  Steam: refusedSteam,
  Epic: refusedMapping(EPIC),
  Xbox: refusedMapping(XBOX)
};

const MISSED = 'the sign-out ends while the connection is lost';

/** What the first status read after the refusal finds, for each order of the refusal and the end. */
const READS = {
  'the page reads the sign-out before it ends': SIGNING_OUT_STATUS,
  'the sign-out ends before the page reads it': {},
  'the first read fails': null,
  [MISSED]: null
};

/**
 * The connection drops, the sign-out ends unheard, and the connection comes back. The Steam window
 * takes its status from the context above it, so for it the read after the reconnect is `hears`.
 */
const reconnect = async (page) => {
  if (!page.server) return page.hears(page.free);
  globalThis.hubConnected = false;
  page.view.render();
  await settle(page.view);
  page.server.status = page.free;
  globalThis.hubConnected = true;
  page.view.render();
  await settle(page.view);
};

test('the text that the login is signing out leaves once the sign-out has ended', async (t) => {
  const failures = [];
  for (const [platform, refused] of Object.entries(SIGN_INS))
    for (const [order, held] of Object.entries(READS)) {
      const label = `${platform}, ${order}`;
      await t.test(label, async (inner) => {
        inner.mock.timers.enable({ apis: ['setTimeout'] });
        await quietConsole(async () => {
          const page = await refused(inner, SIGNING_OUT, held);
          try {
            if (held === SIGNING_OUT_STATUS) {
              await pass(inner, page, 10 * SHOWN_MS);
              if (page.alerts().length === 0) failures.push(`${label}: it left too early`);
              await page.hears(page.free);
            } else if (order === MISSED) {
              await page.hears(SIGNING_OUT_STATUS);
              await reconnect(page);
            } else {
              await page.hears(page.free);
              await pass(inner, page, SHOWN_MS);
            }
            const left = page.alerts();
            if (left.length > 0) failures.push(`${label}: still shows ${left.join(', ')}`);
          } finally {
            page.view.unmount();
          }
        });
      });
    }
  assert.deepEqual(
    failures,
    [],
    `the sign-out is over and the page still says to wait for it:\n${failures.join('\n')}`
  );
});
