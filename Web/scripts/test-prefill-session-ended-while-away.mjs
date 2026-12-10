import assert from 'node:assert/strict';
import test from 'node:test';
import { ofType, textsIn } from './component-tree.mjs';
import { mountPanel } from './prefill-panel.mjs';

/**
 * An admin can end a prefill session while this page's hub is down. The page misses the push, and
 * on reconnect it keeps the held session with the status the server lists, `Canceled`, while the
 * session's own time has not run out. Everything the page says about that session must say it
 * ended, not that it expired: the notice above the page, and the Activity Log line a command click
 * writes. The page translator stands in as the key, so each text read here is an i18n key.
 */

const EXPIRED_KEYS = [
  'prefill.sessionExpired.title',
  'prefill.sessionExpired.message',
  'prefill.errors.sessionExpired'
];

/** Each place the page tells the person why the held session runs nothing. */
const MEMBERS = [
  {
    name: 'the notice above the page',
    keys: async (panel) => textsIn(ofType(panel.drawn(), 'Alert'))
  },
  {
    name: 'the Activity Log line a command click writes',
    ended: 'prefill.log.sessionEndedOnServer',
    keys: async (panel, sent) => {
      await panel.propsOf('PrefillCommandButtons').onCommandClick('clear-temp');
      await panel.settle();
      assert.deepEqual(sent, [], 'a command click on an ended session reached the hub');
      return panel.logs.map((entry) => entry.message);
    }
  }
];

test('a session an admin ended while the hub was down is shown as ended, not expired', async () => {
  assert.ok(MEMBERS.length > 0, 'no place to check');
  const wrong = [];
  for (const member of MEMBERS) {
    const sent = [];
    const panel = await mountPanel({
      signalR: {
        session: { id: 'session-1', status: 'Canceled', loginAttempt: null, maxConcurrentRuns: 1 },
        timeRemaining: 3600,
        hubConnection: { current: { invoke: async (method) => sent.push(method) } }
      }
    });
    try {
      const keys = [...new Set((await member.keys(panel, sent)).map((text) => text.split(' ')[0]))];
      assert.ok(keys.length > 0, `${member.name}: the page said nothing about the ended session`);
      const expired = keys.filter((key) => EXPIRED_KEYS.includes(key));
      if (expired.length > 0) wrong.push(`${member.name} shows ${expired.join(' / ')}`);
      else if (member.ended && !keys.includes(member.ended))
        wrong.push(`${member.name} shows ${keys.join(' / ')}, not ${member.ended}`);
    } finally {
      panel.unmount();
    }
  }
  assert.deepEqual(
    wrong,
    [],
    `a session that was ended (status Canceled, 3600 s left) is shown as expired:\n${wrong.join('\n')}`
  );
});
