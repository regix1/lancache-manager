import assert from 'node:assert/strict';
import test from 'node:test';
import { buttonLabeled } from './component-tree.mjs';
import { ApiError } from './login-hook-drivers.mjs';
import { sessionNamed } from './prefill-page.mjs';
import { mountPanel } from './prefill-panel.mjs';

/**
 * The server drops a Prefill session the moment End session is clicked, while the page keeps showing
 * it until the container is gone, and a failed, canceled or timed-out session stays on the page until
 * a new one is started. Every library read then answers 404. A reload nobody clicked for writes no
 * "Failed to load game library" line for such a session; a Rescan still does.
 */

const LIBRARY_FAILED = 'prefill.log.failedLoadLibrary';
const STEAM_REMOVAL_FAILED = new ApiError(503, {
  error: 'Docker did not remove the container.',
  stageKey: 'errors.prefill.containerRemovalFailed'
});

const clickEndSession = async (panel) => {
  void buttonLabeled(panel.drawn(), 'prefill.endSession').props.onClick();
  await panel.settle();
};

/** Each way a session is over on the server while the page still holds it. */
const ENDED = {
  'End session clicked, container still stopping': {
    end: () => new Promise(() => undefined),
    reach: clickEndSession
  },
  'End session clicked, container not removed': {
    end: async () => {
      throw STEAM_REMOVAL_FAILED;
    },
    reach: clickEndSession
  },
  'session failed': { status: 'Failed' },
  'session canceled': { status: 'Canceled' },
  'session out of time': { timeRemaining: 0 }
};

/** Each source of a library reload that is not a Rescan. */
const RELOADS = {
  'a game finished caching': (panel) => panel.broadcast('PrefillCacheChanged'),
  'a database reset failed': (panel) =>
    panel.broadcast('DatabaseResetProgress', {
      status: 'failed',
      resetTables: ['PrefillCachedApps']
    }),
  'the main hub came back': (panel) => panel.reconnect(),
  'the prefill cache was cleared': (panel) => panel.propsOf('GameSelectionModal').onClearAllCache()
};

const mountEnded = async (serviceId, { end, reach, status = 'Active', timeRemaining = 3600 }) => {
  const panel = await mountPanel({
    serviceId,
    signalR: { session: sessionNamed('session-1', status), isLoggedIn: true, timeRemaining },
    api: { endPrefillSession: end, clearAllPrefillCache: async () => undefined },
    fetch: async (url) => {
      if (String(url).endsWith('/games')) throw new ApiError(404, { error: 'Session not found' });
      return { ok: true, json: async () => ({}) };
    }
  });
  await reach?.(panel);
  return panel;
};

const libraryFailures = (panel) =>
  panel.logs.filter((entry) => entry.message === LIBRARY_FAILED).length;

test('an ended session on the Prefill page logs no library failure for a reload nobody clicked for', async () => {
  const failures = [];
  for (const serviceId of ['steam', 'epic', 'xbox', 'battlenet', 'riot'])
    for (const [ended, session] of Object.entries(ENDED))
      for (const [source, reload] of Object.entries(RELOADS)) {
        // The page is one component for every service, so the others run the broadcast alone.
        if (serviceId !== 'steam' && source !== 'a game finished caching') continue;
        const panel = await mountEnded(serviceId, session);
        try {
          await reload(panel);
          await panel.settle();
          if (libraryFailures(panel) > 0) failures.push(`${serviceId}, ${ended}, ${source}`);
        } finally {
          panel.unmount();
        }
      }
  assert.deepEqual(
    failures,
    [],
    `"Failed to load game library" was logged for:\n${failures.join('\n')}`
  );
});

test('a Rescan of an ended session still logs the library failure', async () => {
  const panel = await mountEnded('steam', ENDED['session failed']);
  try {
    await panel.propsOf('GameSelectionModal').onRescan();
    await panel.settle();
    assert.equal(libraryFailures(panel), 1);
  } finally {
    panel.unmount();
  }
});
