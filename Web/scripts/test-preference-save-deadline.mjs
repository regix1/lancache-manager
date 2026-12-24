import assert from 'node:assert/strict';
import test from 'node:test';
import { advanceSeconds, turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { loadPreferencesService, preferencesServiceUrl } from './transpile-module.mjs';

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

  const { default: preferencesService } = await import(await preferencesServiceUrl());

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

test('a second preference save waits for a 20 s first save and ends as the last one sent', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const sent = [];
  globalThis.fetch = (_url, options) => {
    const request = { value: JSON.parse(options.body), gate: deferred(), second: currentSecond };
    sent.push(request);
    options.signal?.addEventListener('abort', () => request.gate.reject(new Error('aborted')));
    return request.gate.promise;
  };
  let currentSecond = 0;
  try {
    const { preferencesService } = await loadPreferencesService();
    const first = preferencesService.setPreference('sharpCorners', true);
    await turns(4);
    assert.equal(sent.length, 1);

    let second;
    let firstDone = null;
    void first.then((answer) => {
      firstDone = { answer, second: currentSecond };
    });
    await advanceSeconds(
      t,
      20,
      (sec) => {
        currentSecond = sec;
      },
      async (sec) => {
        if (sec === 2) {
          second = preferencesService.setPreference('sharpCorners', false);
          await turns(4);
        }
        if (sec < 20) {
          assert.equal(sent.length, 1, `second save left at ${sec} s before first save answered`);
          assert.equal(firstDone, null, `first save gave up early at ${sec} s`);
        }
        if (sec === 20) {
          sent[0].gate.resolve({ ok: true });
          await turns(4);
        }
      }
    );

    assert.deepEqual(firstDone, { answer: 'saved', second: 20 });
    assert.equal(sent.length, 2);
    assert.equal(sent[1].second, 20);
    assert.equal(sent[1].value, false);
    sent[1].gate.resolve({ ok: true });
    assert.equal(await second, 'saved');
  } finally {
    delete globalThis.fetch;
  }
});

test('a preference save with no answer ends at 30 s with noAnswer once and releases the next save', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const sent = [];
  let currentSecond = 0;
  globalThis.fetch = (_url, options) => {
    const request = { value: JSON.parse(options.body), gate: deferred(), second: currentSecond };
    sent.push(request);
    options.signal?.addEventListener('abort', () => request.gate.reject(new Error('aborted')));
    return request.gate.promise;
  };
  try {
    const { preferencesService } = await loadPreferencesService();
    const firstAnswers = [];
    void preferencesService.setPreference('sharpCorners', true).then((answer) => {
      firstAnswers.push({ answer, second: currentSecond });
    });
    await turns(4);
    const second = preferencesService.setPreference('sharpCorners', false);
    await turns(4);

    await advanceSeconds(
      t,
      30,
      (sec) => {
        currentSecond = sec;
      },
      async (sec) => {
        if (sec < 30) {
          assert.equal(firstAnswers.length, 0, `first save ended early at ${sec} s`);
          assert.equal(sent.length, 1, `second save left early at ${sec} s`);
        }
      }
    );

    assert.deepEqual(firstAnswers, [{ answer: 'noAnswer', second: 30 }]);
    assert.equal(sent.length, 2);
    assert.equal(sent[1].second, 30);
    assert.equal(sent[1].value, false);
    sent[1].gate.resolve({ ok: true });
    assert.equal(await second, 'saved');
  } finally {
    delete globalThis.fetch;
  }
});

test('a waiting preference save is dropped with failed when the session changes, and sent when it stays', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const { label, nextSession, expectedSent, expectedSecond } of [
      { label: 'sign-out', nextSession: null, expectedSent: 1, expectedSecond: 'failed' },
      { label: 'new user', nextSession: 'session-2', expectedSent: 1, expectedSecond: 'failed' },
      { label: 'same session', nextSession: 'session-1', expectedSent: 2, expectedSecond: 'saved' }
    ]) {
      const sent = [];
      globalThis.fetch = (_url, options) => {
        const request = { value: JSON.parse(options.body), gate: deferred() };
        sent.push(request);
        return request.gate.promise;
      };
      const { preferencesService, auth } = await loadPreferencesService('session-1');
      const first = preferencesService.setPreference('sharpCorners', true);
      await turns(4);
      const second = preferencesService.setPreference('sharpCorners', false);
      await turns(4);
      auth.sessionId = nextSession;
      sent[0].gate.resolve({ ok: true });
      await turns(4);
      if (sent[1]) sent[1].gate.resolve({ ok: true });

      assert.equal(await first, 'saved', label);
      assert.equal(await second, expectedSecond, label);
      assert.equal(sent.length, expectedSent, label);
    }
  } finally {
    delete globalThis.fetch;
  }
});
