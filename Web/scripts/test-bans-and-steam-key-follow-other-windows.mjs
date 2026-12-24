import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { rereadsAfter } from './reset-readers.mjs';

/**
 * Another admin's ban, lift or Steam Web API key change reaches an open page only if the page reads
 * its list again when the server announces the change.
 */
const readers = [
  {
    event: 'PrefillBansChanged',
    file: 'src/components/features/management/sections/PrefillSessionsSection.tsx',
    values: { mockMode: false },
    read: 'loadBans'
  },
  {
    event: 'SteamWebApiKeyChanged',
    file: 'src/hooks/useSteamWebApiStatus.ts',
    values: {},
    read: 'fetchStatus'
  }
];

for (const { event, file, values, read } of readers) {
  test(`${event} makes the open page read again`, async () => {
    const seen = await quietConsole(() =>
      rereadsAfter({ file, values, rereads: [read] }, (socket) => socket.deliver(event))
    );
    assert.deepEqual(seen.asked, [read]);
  });
}
