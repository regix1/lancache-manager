import assert from 'node:assert/strict';
import test from 'node:test';
import { advanceSeconds, turns } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { loadPreferencesService } from './transpile-module.mjs';

/**
 * The clock a reader picks stays on screen until the save behind it answers, so the save has to
 * answer. A request left on a connection that is never reset has no end of its own: the socket sits
 * open, the promise never settles, and the picked clock is held for as long as the tab lives, over
 * every later change the server sends. The deadline on the request is what makes the failure
 * arrive.
 */

const CLOCK = { useUtcTimezone: true, useLocalTimezone: false, use24HourFormat: true };
const SECOND_CLOCK = { useUtcTimezone: false, useLocalTimezone: true, use24HourFormat: false };

/** Turns of the event loop, to tell an answer that is slow from one that is never coming. */
const noAnswer = async () => {
  for (let turn = 0; turn < 5; turn += 1) {
    await new Promise((resolve) => setImmediate(resolve));
  }
  return 'no answer';
};

test('a clock save that is answered carries a deadline and reports what the server said', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });

  const signals = [];
  globalThis.fetch = async (url, options) => {
    signals.push(options.signal);
    return { ok: true };
  };

  const { preferencesService } = await loadPreferencesService();
  const answer = await Promise.race([preferencesService.setClockPreferences(CLOCK), noAnswer()]);

  assert.ok(signals[0], 'the request has to carry the deadline, or nothing can end it');
  assert.equal(
    answer,
    'saved',
    'the deadline must not get in the way of a save the server answered'
  );

  delete globalThis.fetch;
});

/**
 * A refusal and a silence are different news. Told apart, the reader can be given a message that
 * claims only what the client knows; told the same, a save that is still committing is reported as
 * one that went nowhere and the broadcast then moves the clock anyway.
 */
test('a clock save the server refuses is told apart from one it never answered', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });

  globalThis.fetch = async () => ({ ok: false, status: 403 });

  const { preferencesService } = await loadPreferencesService();
  const answer = await Promise.race([preferencesService.setClockPreferences(CLOCK), noAnswer()]);

  assert.equal(answer, 'failed', 'a status the server sent back is an answer, not a silence');

  delete globalThis.fetch;
});

/**
 * Runs last, because the save it leaves outstanding is one every later clock save queues behind.
 */
test('a clock save nothing ever answers ends by itself', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });

  const requests = [];
  globalThis.fetch = (url, options) => {
    requests.push(String(url));
    // The connection the browser never gets an answer on and is never told about.
    return new Promise((_, reject) => {
      options.signal?.addEventListener('abort', () => reject(new Error('aborted')));
    });
  };

  const { preferencesService } = await loadPreferencesService();
  const saving = preferencesService.setClockPreferences(CLOCK);
  await new Promise((resolve) => setImmediate(resolve));

  assert.equal(
    requests.length,
    1,
    'the save has to have gone out before the deadline is waited on'
  );
  t.mock.timers.tick(30000);

  const answer = await Promise.race([saving, noAnswer()]);
  assert.equal(
    answer,
    'noAnswer',
    'a save with no answer has to end, and has to end as the silence it was'
  );

  delete globalThis.fetch;
});

test('a second clock save waits for a 20 s first save and ends as the last one sent', async (t) => {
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
    const first = preferencesService.setClockPreferences(CLOCK);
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
          second = preferencesService.setClockPreferences(SECOND_CLOCK);
          await turns(4);
        }
        if (sec < 20) {
          assert.equal(sent.length, 1, `second clock save left at ${sec} s before first answered`);
          assert.equal(firstDone, null, `first clock save gave up early at ${sec} s`);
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
    assert.deepEqual(sent[1].value, SECOND_CLOCK);
    sent[1].gate.resolve({ ok: true });
    assert.equal(await second, 'saved');
  } finally {
    delete globalThis.fetch;
  }
});

test('a clock save with no answer ends at 30 s with noAnswer once and releases the next save', async (t) => {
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
    void preferencesService.setClockPreferences(CLOCK).then((answer) => {
      firstAnswers.push({ answer, second: currentSecond });
    });
    await turns(4);
    const second = preferencesService.setClockPreferences(SECOND_CLOCK);
    await turns(4);

    await advanceSeconds(
      t,
      30,
      (sec) => {
        currentSecond = sec;
      },
      async (sec) => {
        if (sec < 30) {
          assert.equal(firstAnswers.length, 0, `first clock save ended early at ${sec} s`);
          assert.equal(sent.length, 1, `second clock save left early at ${sec} s`);
        }
      }
    );

    assert.deepEqual(firstAnswers, [{ answer: 'noAnswer', second: 30 }]);
    assert.equal(sent.length, 2);
    assert.equal(sent[1].second, 30);
    assert.deepEqual(sent[1].value, SECOND_CLOCK);
    sent[1].gate.resolve({ ok: true });
    assert.equal(await second, 'saved');
  } finally {
    delete globalThis.fetch;
  }
});

test('a waiting clock save is dropped with failed when the session changes, and sent when it stays', async (t) => {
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
      const first = preferencesService.setClockPreferences(CLOCK);
      await turns(4);
      const second = preferencesService.setClockPreferences(SECOND_CLOCK);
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
