import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessionPreferences, quietConsole } from './component-hooks.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * An admin's window reads another session's preferences. When a change takes that read's place without
 * starting a read of its own (that session's own row arriving, a guest reset, a full reset), the rate an
 * admin set while the read was out belongs to no read any more, so the next read of that session shows
 * the rate the server answers.
 */

const GUEST = 'guest-1';
const guestRead = `/api/user-preferences/session/${GUEST}`;

const guestRow = (refreshRate) => ({
  selectedTheme: null,
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  showDatasourceLabels: true,
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  refreshRate,
  refreshRateLocked: null,
  allowedTimeFormats: null
});

/** Answers every read of the admin's own row, so only the guest's reads stay held. */
const answerOwnReads = async (page) => {
  for (const read of page.reads.filter((held) => held.args[0] !== guestRead)) {
    page.reads.splice(page.reads.indexOf(read), 1);
    read.resolve(reply(200, { selectedTheme: 'dark-default' }));
  }
  await page.settle();
};

const TAKERS = {
  "the session's own row": (socket) =>
    socket.deliver('UserPreferencesUpdated', { sessionId: GUEST, preferences: guestRow('SLOW') }),
  'a guest reset': (socket) => socket.deliver('UserPreferencesReset', { sessionType: 'guest' }),
  'a full reset': (socket) => socket.deliver('UserPreferencesReset', {})
};

test("a read whose place another change took leaves no admin rate over the session's next read", async () => {
  await quietConsole(async () => {
    const wrong = [];
    for (const [taker, take] of Object.entries(TAKERS)) {
      for (const order of ordersOf(['admin sets SLOW', 'read taken', 'old read answers'])) {
        const page = await mountSessionPreferences('admin-session');
        try {
          page.drawOnce();
          await page.settle();
          await answerOwnReads(page);

          void page.shown().loadSessionPreferences(GUEST);
          await page.settle();
          const [oldRead] = page.reads.filter((held) => held.args[0] === guestRead);
          assert.ok(oldRead, "the guest's read went out");
          page.reads.splice(page.reads.indexOf(oldRead), 1);

          for (const step of order) {
            if (step === 'admin sets SLOW')
              page.socket.deliver('GuestRefreshRateUpdated', {
                sessionId: GUEST,
                refreshRate: 'SLOW'
              });
            else if (step === 'read taken') take(page.socket);
            else oldRead.resolve(reply(200, guestRow('STANDARD')));
            await page.settle();
            await answerOwnReads(page);
          }

          // Later the server holds LIVE for the guest, and the admin's window reads that session again.
          void page.shown().loadSessionPreferences(GUEST);
          await page.settle();
          const [nextRead] = page.reads.filter((held) => held.args[0] === guestRead);
          assert.ok(nextRead, `${taker}, ${order.join(', ')}: the next read went out`);
          page.reads.splice(page.reads.indexOf(nextRead), 1);
          nextRead.resolve(reply(200, guestRow('LIVE')));
          await page.settle();

          const shown = page.shown().getSessionPreferences(GUEST)?.refreshRate;
          if (shown !== 'LIVE') wrong.push(`${taker}, ${order.join(', ')}: shows ${shown}`);
        } finally {
          page.unmount();
        }
      }
    }
    assert.deepEqual(
      wrong,
      [],
      `the server answered LIVE, yet the row kept the rate set during the dropped read: ${wrong.join('; ')}`
    );
  });
});
