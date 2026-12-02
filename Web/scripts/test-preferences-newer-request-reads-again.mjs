import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessionPreferences, quietConsole } from './component-hooks.mjs';
import { failReset } from './reset-readers.mjs';

/**
 * A request made after a change, such as a preferences reset, can meet a preferences load that was
 * sent before that change. That load's answer predates the change, so the request does not get it:
 * the older answer is dropped and the session is read again, and the newer answer is what shows.
 * The two overlapping loads are driven for the reset broadcast and for a database reset that failed
 * after it may have deleted the rows.
 */

const SESSION = 'session-own';

const answer = (body) => ({
  ok: true,
  status: 200,
  json: async () => body,
  text: async () => JSON.stringify(body)
});

const CHANGES = {
  'a preferences reset': (socket) => socket.deliver('UserPreferencesReset', {}),
  'a failed database reset': (socket) => failReset(socket, ['UserPreferences'])
};

for (const [change, send] of Object.entries(CHANGES)) {
  test(`a load sent before ${change} does not answer the request made after it`, async () => {
    await quietConsole(async () => {
      const page = await mountSessionPreferences(SESSION);
      try {
        page.drawOnce();
        await page.settle();
        assert.equal(page.reads.length, 1, 'the mount load is out');

        send(page.socket);
        await page.settle();
        page.reads[0].resolve(answer({ selectedTheme: 'before-the-change' }));
        await page.settle();

        assert.equal(page.reads.length, 2, 'the session was not read again after the change');
        page.reads[1].resolve(answer({ selectedTheme: 'after-the-change' }));
        await page.settle();
        assert.equal(page.shown().currentPreferences?.selectedTheme, 'after-the-change');
      } finally {
        page.unmount();
      }
    });
  });
}
