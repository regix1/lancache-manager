import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessionPreferences, quietConsole } from './component-hooks.mjs';
import { failReset } from './reset-readers.mjs';
import { reply } from './sign-out-auth-service.mjs';

/**
 * When a guest preference read is still in flight and a guest-scoped UserPreferencesReset or a
 * failed DatabaseResetProgress covering UserPreferences arrives, the pre-reset read must not
 * write stale preferences or thread caps into state after the reset.
 */

const guestRead = (sessionId) => `/api/user-preferences/session/${sessionId}`;

/** The admin's provider with the admin's own first read answered, so only guest reads remain. */
const mountAdminPreferences = async () => {
  const page = await mountSessionPreferences('admin-session');
  page.drawOnce();
  await page.settle();
  const ownAnswer = reply(200, { selectedTheme: 'dark-default', steamMaxThreadCount: null });
  while (page.reads.length > 0) {
    page.reads.shift().resolve(ownAnswer);
    await page.settle();
  }
  return page;
};

test('guest-scoped UserPreferencesReset drops an in-flight guest preference read', async () => {
  await quietConsole(async () => {
    const page = await mountAdminPreferences();
    try {
      const loadPromise = page.shown().loadSessionPreferences('guest-1');
      await page.settle();
      assert.equal(page.reads.length, 1);
      assert.equal(page.reads[0].args[0], guestRead('guest-1'));

      page.socket.deliver('UserPreferencesReset', { sessionType: 'guest' });
      await page.settle();

      // The pre-reset read now finishes with old pre-reset values.
      const staleAnswer = reply(200, {
        selectedTheme: 'stale-theme',
        sharpCorners: true,
        steamMaxThreadCount: 12
      });
      page.reads.shift().resolve(staleAnswer);
      await loadPromise;
      await page.settle();

      const stored = page.shown().getSessionPreferences('guest-1');
      assert.equal(
        stored?.selectedTheme ?? null,
        null,
        'in-flight pre-reset guest read wrote stale preferences after UserPreferencesReset'
      );
      assert.equal(
        stored?.steamMaxThreadCount ?? null,
        null,
        'in-flight pre-reset guest read wrote stale thread cap after UserPreferencesReset'
      );
    } finally {
      page.unmount();
    }
  });
});

test('failed DatabaseResetProgress covering UserPreferences re-reads in-flight sessions', async () => {
  await quietConsole(async () => {
    const page = await mountAdminPreferences();
    try {
      const firstLoad = page.shown().loadSessionPreferences('guest-2');
      await page.settle();
      assert.equal(page.reads.length, 1);
      assert.equal(page.reads[0].args[0], guestRead('guest-2'));

      failReset(page.socket, ['UserPreferences']);
      await page.settle();

      const readsForGuest = page.reads.filter((read) => read.args[0] === guestRead('guest-2'));
      assert.ok(
        readsForGuest.length >= 2,
        `expected a follow-up read for in-flight guest-2 after failed DatabaseResetProgress, got ${readsForGuest.length}`
      );

      // Release all pending reads so promises settle cleanly.
      while (page.reads.length > 0) {
        page.reads.shift().resolve(reply(200, { selectedTheme: null, steamMaxThreadCount: null }));
      }
      await firstLoad;
    } finally {
      page.unmount();
    }
  });
});
