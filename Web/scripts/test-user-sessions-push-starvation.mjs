import assert from 'node:assert/strict';
import test from 'node:test';
import { mountSessions, prefillServiceConfig } from './user-sessions-hook.mjs';

/**
 * While a session-list read is in flight, repeated in-place pushes (`SessionLastSeenUpdated`,
 * `UserSessionDeleted`, `GuestPrefillPermissionChanged`) must restart the older read at most once,
 * keep their in-place changes over the replacement read's answer, and queue at most one follow-up
 * read when a reload event arrives meanwhile instead of starving the list with a fresh GET per push.
 */

const steam = prefillServiceConfig('steam');

const sessionRow = (id, fields = {}) => ({
  id,
  sessionType: 'guest',
  lastSeenAt: '2026-11-24T10:00:00Z',
  [steam.sessionEnabledField]: false,
  [steam.sessionExpiresAtField]: null,
  ...fields
});

test('repeated in-place session pushes restart an in-flight read at most once and keep every pushed edit', async () => {
  const wrong = [];

  // Case 1: burst of in-place pushes during the initial read.
  const burst = mountSessions();
  try {
    burst.server.sessions = [
      sessionRow('guest-a'),
      sessionRow('guest-b'),
      sessionRow('guest-c', { deviceName: 'Desk' })
    ];
    burst.shown();
    await burst.settle();
    assert.equal(burst.reads.length, 1, 'mount sent one session read');

    // First push arrives after the mount read left -> triggers at most one replacement read.
    burst.server.sessions = [
      sessionRow('guest-a', { lastSeenAt: '2026-11-24T10:01:00Z' }),
      sessionRow('guest-b'),
      sessionRow('guest-c', { deviceName: 'Hallway' })
    ];
    burst.hub.deliver('SessionLastSeenUpdated', {
      sessionId: 'guest-a',
      lastSeenAt: '2026-11-24T10:01:00Z'
    });
    await burst.settle();

    // Subsequent in-place pushes arrive while the replacement read is still in flight.
    burst.server.sessions = [
      sessionRow('guest-a', {
        lastSeenAt: '2026-11-24T10:02:00Z',
        [steam.sessionEnabledField]: true,
        [steam.sessionExpiresAtField]: '2026-11-24T12:00:00Z'
      }),
      sessionRow('guest-c', { deviceName: 'Hallway' })
    ];
    burst.hub.deliver('SessionLastSeenUpdated', {
      sessionId: 'guest-a',
      lastSeenAt: '2026-11-24T10:02:00Z'
    });
    burst.hub.deliver('UserSessionDeleted', { sessionId: 'guest-b', sessionType: 'guest' });
    burst.hub.deliver('GuestPrefillPermissionChanged', {
      sessionId: 'guest-a',
      enabled: true,
      service: 'steam',
      prefillExpiresAt: '2026-11-24T12:00:00Z'
    });
    await burst.settle();

    if (burst.reads.length > 2) {
      wrong.push(
        `four in-place pushes during an in-flight read started ${burst.reads.length} GETs instead of restarting at most once (2 GETs)`
      );
    }

    // Answer the first two GETs (original + one replacement); the list must finish loading with all pushed changes intact.
    const firstTwo = burst.reads.splice(0, 2);
    for (const answer of firstTwo) {
      answer();
      await burst.settle();
    }
    const afterBurst = burst.shown();
    if (afterBurst.loading || !afterBurst.loaded) {
      wrong.push(
        `after the original and one replacement GET answered, the session list stayed loading=${afterBurst.loading}, loaded=${afterBurst.loaded}`
      );
    }
    const guestA = afterBurst.sessions.find((row) => row.id === 'guest-a');
    const guestB = afterBurst.sessions.find((row) => row.id === 'guest-b');
    const guestC = afterBurst.sessions.find((row) => row.id === 'guest-c');
    if (guestA?.lastSeenAt !== '2026-11-24T10:02:00Z') {
      wrong.push(`guest-a lastSeenAt is ${guestA?.lastSeenAt ?? 'missing'}`);
    }
    if (guestA?.[steam.sessionEnabledField] !== true) {
      wrong.push(`guest-a steam prefill is ${guestA?.[steam.sessionEnabledField]}`);
    }
    if (guestB) {
      wrong.push('deleted guest-b reappeared from the replacement read');
    }
    if (guestC?.deviceName !== 'Hallway') {
      wrong.push(`guest-c deviceName is ${guestC?.deviceName ?? 'missing'}`);
    }
  } finally {
    burst.unmount();
  }

  // Case 2: reload events arriving during an already-restarted read queue at most one follow-up read.
  const reloadDuringRestart = mountSessions();
  try {
    reloadDuringRestart.server.sessions = [sessionRow('guest-1')];
    reloadDuringRestart.shown();
    await reloadDuringRestart.settle();

    reloadDuringRestart.hub.deliver('SessionLastSeenUpdated', {
      sessionId: 'guest-1',
      lastSeenAt: '2026-11-24T10:01:00Z'
    });
    await reloadDuringRestart.settle();

    reloadDuringRestart.server.sessions = [sessionRow('guest-1'), sessionRow('guest-2')];
    reloadDuringRestart.hub.deliver('UserSessionCreated', {});
    reloadDuringRestart.hub.deliver('GuestDurationUpdated', {});
    reloadDuringRestart.server.sessions = [
      sessionRow('guest-1', { lastSeenAt: '2026-11-24T10:03:00Z' }),
      sessionRow('guest-2')
    ];
    reloadDuringRestart.hub.deliver('SessionLastSeenUpdated', {
      sessionId: 'guest-1',
      lastSeenAt: '2026-11-24T10:03:00Z'
    });
    await reloadDuringRestart.settle();

    if (reloadDuringRestart.reads.length > 2) {
      wrong.push(
        `pushes and reload events while the replacement read was still out piled up ${reloadDuringRestart.reads.length} concurrent GETs`
      );
    }

    let totalAnswered = 0;
    while (reloadDuringRestart.reads.length > 0 && totalAnswered < 6) {
      reloadDuringRestart.reads.shift()();
      totalAnswered += 1;
      await reloadDuringRestart.settle();
    }
    if (totalAnswered > 3) {
      wrong.push(`session list sent ${totalAnswered} total GETs instead of at most 3`);
    }
    const finalSessions = reloadDuringRestart.shown();
    if (!finalSessions.sessions.some((row) => row.id === 'guest-2')) {
      wrong.push('follow-up read after reload event did not bring guest-2');
    }
    if (
      finalSessions.sessions.find((row) => row.id === 'guest-1')?.lastSeenAt !==
      '2026-11-24T10:03:00Z'
    ) {
      wrong.push('follow-up read overwrote guest-1 lastSeenAt push');
    }
  } finally {
    reloadDuringRestart.unmount();
  }

  assert.deepEqual(
    wrong,
    [],
    `in-place SignalR pushes discarded and restarted the session list read on every push: ${wrong.join('; ')}`
  );
});
