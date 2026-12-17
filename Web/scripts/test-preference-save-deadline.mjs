import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { moduleUrl, preferencesServiceUrl } from './transpile-module.mjs';

/**
 * Every save of a preference queues the next save of the same preference behind it, so a save the
 * server never answers has to end by itself. Without a deadline the request sits on a connection
 * that is never reset, and every later pick of that switch, or of the theme, waits behind it for as
 * long as the tab lives and never reaches the server.
 */

const LIMIT_MS = 60000;

/** Turns of the event loop, to tell an answer that is slow from one that is never coming. */
const noAnswer = () => turns(5).then(() => 'no answer');

test('a preference save nothing answers ends by itself, so the next save of that preference reaches the server', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });

  // The first request to each address is the connection the browser never gets an answer on and is
  // never told about; every later one is answered.
  const requests = [];
  globalThis.fetch = (url, options) => {
    const address = String(url);
    const earlier = requests.filter((sent) => sent === address).length;
    requests.push(address);
    if (earlier > 0) return Promise.resolve({ ok: true });
    return new Promise((_, reject) => {
      options.signal?.addEventListener('abort', () => reject(new Error('aborted')));
    });
  };

  const { default: preferencesService } = await import(
    await preferencesServiceUrl({
      './api.service': moduleUrl(
        `export default class ApiService {
           static getJsonFetchOptions(body, options = {}) {
             return { ...options, body: JSON.stringify(body) };
           }
         }`
      )
    })
  );

  // Every way the service saves a preference, each with the answer a save the server took gives.
  const saves = [
    {
      name: 'setPreference',
      address: '/api/user-preferences/sharpCorners',
      save: (pick) => preferencesService.setPreference('sharpCorners', pick),
      saved: 'saved'
    },
    {
      name: 'setClockPreferences',
      address: '/api/user-preferences/clock',
      save: (pick) =>
        preferencesService.setClockPreferences({
          useUtcTimezone: pick,
          useLocalTimezone: false,
          use24HourFormat: pick
        }),
      saved: 'saved'
    }
  ];
  assert.ok(saves.length > 0);

  const failures = [];
  for (const { name, address, save, saved } of saves) {
    const sentTo = () => requests.filter((sent) => sent === address).length;
    const first = save(true);
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(
      sentTo(),
      1,
      `${name}: the first save has to have gone out before anything is waited on`
    );

    const next = save(false);
    await new Promise((resolve) => setImmediate(resolve));
    t.mock.timers.tick(LIMIT_MS);

    const firstAnswer = await Promise.race([first, noAnswer()]);
    const nextAnswer = await Promise.race([next, noAnswer()]);
    if (firstAnswer === 'no answer' || sentTo() !== 2 || nextAnswer !== saved) {
      failures.push(
        `${name}: ${LIMIT_MS / 1000} s after a save nothing answered, that save answered ` +
          `${String(firstAnswer)} and the next save of the same preference went out ${sentTo() - 1} ` +
          `time(s) and answered ${String(nextAnswer)}`
      );
    }
  }

  assert.deepEqual(failures, [], failures.join('\n'));

  delete globalThis.fetch;
});
