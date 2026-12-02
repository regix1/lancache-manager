import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { heldTimers } from './removal-managers.mjs';

/**
 * While the log mount stalls, the server waits its log-mount bound for one read and then answers:
 * `/api/system/config` with a 503 naming the mount, `/api/system/permissions` with logs missing and
 * Docker still answered. The page must wait for those answers, so it shows the mount reason on
 * first load and keeps the Docker flag, instead of giving up first and showing "timed out" or
 * Docker unavailable. The bound is read from the server's own source, so a shorter server bound
 * counts as well as a longer page limit.
 */

const LOG_MOUNT = new URL(
  '../../Api/LancacheManager/Infrastructure/Utilities/LogMount.cs',
  import.meta.url
);
// The time the answer takes to reach the page once the server stops waiting.
const REPLY_MS = 500;
const MOUNT_REASON = 'errors.logs.mountNotAnswering';

/** The server's log-mount bound in milliseconds, from `LogMount.AnswerLimit`. */
const serverBoundMs = () => {
  const text = readFileSync(LOG_MOUNT, 'utf8');
  const found = /AnswerLimit\s*=\s*TimeSpan\.From(Seconds|Milliseconds)\((\d+(?:\.\d+)?)\)/.exec(
    text
  );
  assert.ok(
    found,
    'LogMount.cs no longer declares AnswerLimit, so this check has no bound to read'
  );
  return Number(found[2]) * (found[1] === 'Seconds' ? 1000 : 1);
};

/**
 * One request the server answers only when the test says so. Aborting it rejects it the way the
 * browser does.
 */
const heldServer = () => {
  const requests = [];
  const fetch = (url, options) =>
    new Promise((resolve, reject) => {
      const request = { url, resolve, aborted: false };
      requests.push(request);
      options?.signal?.addEventListener('abort', () => {
        request.aborted = true;
        reject(new DOMException('The operation was aborted.', 'AbortError'));
      });
    });
  return { requests, fetch };
};

const CONFIG = 'src/contexts/ConfigContext.tsx';
const PERMISSIONS = 'src/hooks/useDirectoryPermissions.ts';

test('a stalled log mount shows its own reason on the config load and the permissions check, not a page timeout', async () => {
  const answerAt = serverBoundMs() + REPLY_MS;
  const wrong = [];

  // GET /api/system/config: the server's 503 after its bound.
  {
    const timers = heldTimers();
    const server = heldServer();
    const { draw } = mount(CONFIG, 'ConfigProvider', {
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ isConnected: true }),
      ApiService: {
        getFetchOptions: (options) => options,
        handleResponse: async (response) => {
          if (!response.ok) throw new Error(response.body.stageKey);
          return response.body;
        }
      },
      getErrorMessage: (error) => error.message,
      setServerTimezone: () => undefined,
      API_BASE: '/api',
      window: { setTimeout: timers.setTimeout, clearTimeout: timers.clearTimeout },
      fetch: server.fetch
    });
    draw({ children: null });
    await turns(2);
    assert.equal(server.requests.length, 1, 'the page asked for its config once');
    timers.fireDueBy(answerAt);
    for (const request of server.requests.filter((entry) => !entry.aborted))
      request.resolve({ ok: false, status: 503, body: { stageKey: MOUNT_REASON } });
    await turns(4);
    const card = elementsIn(draw({ children: null })).find(
      (element) => element.type?.name === 'StartupErrorCard'
    );
    if (card?.props.message !== MOUNT_REASON)
      wrong.push(
        `${CONFIG}: the config load shows "${card?.props.message}" where the server answers "${MOUNT_REASON}" after ${answerAt} ms`
      );
  }

  // GET /api/system/permissions: the degraded answer after the bound.
  {
    const timers = heldTimers();
    const server = heldServer();
    const { draw } = mount(PERMISSIONS, 'useDirectoryPermissions', {
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      ApiService: { getFetchOptions: (options) => options },
      assertOk: async () => undefined,
      i18n: { t: (key) => key },
      setTimeout: timers.setTimeout,
      clearTimeout: timers.clearTimeout,
      fetch: server.fetch
    });
    draw();
    await turns(2);
    assert.equal(server.requests.length, 1, 'the page asked for the permissions once');
    timers.fireDueBy(answerAt);
    for (const request of server.requests.filter((entry) => !entry.aborted))
      request.resolve({
        ok: true,
        json: async () => ({
          logs: { readOnly: false, exists: false, writable: false, path: '/logs' },
          cache: { readOnly: false, exists: true, writable: true, path: '/cache' },
          dockerSocket: { available: true }
        })
      });
    await turns(4);
    const shown = draw();
    if (!shown.dockerSocketAvailable || shown.logsExist || shown.error !== null)
      wrong.push(
        `${PERMISSIONS}: the permissions check shows Docker ${shown.dockerSocketAvailable ? 'available' : 'unavailable'}, logs ${shown.logsExist ? 'present' : 'missing'} and error "${shown.error}" where the server answers Docker available and logs missing after ${answerAt} ms`
      );
  }

  assert.deepEqual(
    wrong,
    [],
    `the page gives up before the server's log-mount bound (${serverBoundMs()} ms) answers:\n${wrong.join('\n')}`
  );
});
