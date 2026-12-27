import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import test, { mock } from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import typescript from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  ACTIVITY_LOG_KEY,
  hubServer,
  leavePage,
  mountPage,
  sessionNamed
} from './prefill-page.mjs';
import { bindLifted, liftHookCallback, compileToUrl, moduleUrl } from './transpile-module.mjs';

const webRoot = resolve(import.meta.dirname, '..');
const PANEL_PATH = resolve(webRoot, 'src/components/features/prefill/PrefillPanel.tsx');
const LOADING_PATH = '../src/components/features/prefill/PrefillLoadingState.tsx';
const NETWORK_PATH = '../src/components/features/prefill/NetworkStatusSection.tsx';

globalThis.React = React;

const stubComponent = (name) =>
  moduleUrl(
    `export const ${name} = (props) => React.createElement('div', { 'data-stub': ${JSON.stringify(name)}, className: props.className }, props.children);`
  );

const { PrefillLoadingState } = await import(
  await compileToUrl(
    LOADING_PATH,
    {
      react: import.meta.resolve('react'),
      'react-i18next': moduleUrl(
        `export const useTranslation = () => ({ t: (key, values) => values ? key + ':' + JSON.stringify(values) : key });`
      ),
      '../../ui/Card': moduleUrl(
        `export const Card = (props) => React.createElement('div', { className: props.className }, props.children);
         export const CardContent = (props) => React.createElement('div', { className: props.className }, props.children);`
      ),
      '@components/common/LoadingSpinner': moduleUrl(
        `export default (props) => React.createElement('span', { className: props.className });`
      ),
      '@utils/formatters': moduleUrl(
        `export const formatBytes = (bytes) => Math.round(bytes / 1024 / 1024) + ' MB';`
      )
    },
    { jsx: typescript.JsxEmit.React }
  )
);

const { NetworkStatusSection } = await import(
  await compileToUrl(
    NETWORK_PATH,
    {
      react: import.meta.resolve('react'),
      'react-i18next': moduleUrl(`export const useTranslation = () => ({ t: (key) => key });`),
      'lucide-react': moduleUrl(
        `export const CheckCircle2 = () => null, XCircle = CheckCircle2, AlertTriangle = CheckCircle2, Info = CheckCircle2, ChevronDown = CheckCircle2;`
      ),
      '../../ui/Alert': stubComponent('Alert'),
      '../../ui/Button': stubComponent('Button'),
      '../../ui/CollapsibleRegion': stubComponent('CollapsibleRegion'),
      '../../ui/HelpPopover': stubComponent('HelpPopover'),
      '@utils/statusVariant': await compileToUrl('../src/utils/statusVariant.ts')
    },
    { jsx: typescript.JsxEmit.React }
  )
);

const tick = async (page, ms) => {
  mock.timers.tick(ms);
  await page.settle();
};

const createCustomHubServer = (handler) => {
  const server = { listed: [], created: undefined, subscribed: [], connections: [] };
  const base = hubServer();
  server.build = () => {
    const connection = base.build();
    const index = base.connections.length - 1;
    connection.invoke = (method, ...args) => handler(server, connection, index, method, args);
    server.connections.push(connection);
    return connection;
  };
  return server;
};

test('PrefillLoadingState draws each step with fixed height classes and status role on title only', () => {
  const render = (props) =>
    renderToStaticMarkup(
      React.createElement(PrefillLoadingState, { serviceId: 'steam', ...props })
    );

  const checking = render({ status: 'checking' });
  assert.match(
    checking,
    /role="status"[^>]*min-h-14 sm:min-h-7[^>]*>prefill\.loading\.lookingForSession</
  );
  assert.match(checking, /min-h-10[^>]*>prefill\.loading\.mayTakeMoment</);

  const preparing = render({
    status: 'creating',
    start: { step: 'Preparing', downloadedBytes: null, session: null }
  });
  assert.match(preparing, /prefill\.loading\.creatingSession/);
  assert.match(preparing, /prefill\.loading\.mayTakeMoment/);

  const downloadingUnknown = render({
    status: 'creating',
    start: { step: 'DownloadingImage', downloadedBytes: 0, session: null }
  });
  assert.match(downloadingUnknown, /prefill\.loading\.downloadingImage/);
  assert.match(downloadingUnknown, /prefill\.loading\.mayTakeMoment/);

  const downloadingAmount = render({
    status: 'creating',
    start: { step: 'DownloadingImage', downloadedBytes: 5 * 1024 * 1024, session: null }
  });
  assert.match(downloadingAmount, /prefill\.loading\.downloadingImage/);
  assert.match(
    downloadingAmount,
    /prefill\.loading\.downloadedSoFar:\{&quot;size&quot;:&quot;5 MB&quot;\}/
  );
  assert.equal((downloadingAmount.match(/role="status"/g) ?? []).length, 1);

  const startingNormal = render({
    status: 'creating',
    start: { step: 'StartingContainer', downloadedBytes: null, session: null }
  });
  assert.match(startingNormal, /prefill\.loading\.startingContainer/);
  assert.match(startingNormal, /prefill\.loading\.mayTakeMoment/);

  const startingOlder = render({
    status: 'creating',
    start: { step: 'StartingContainer', downloadedBytes: 2 * 1024 * 1024, session: null }
  });
  assert.match(startingOlder, /prefill\.loading\.startingContainer/);
  assert.match(startingOlder, /prefill\.loading\.olderImage/);

  const lostDuringDownload = render({
    status: 'creating',
    start: { step: 'DownloadingImage', downloadedBytes: 5 * 1024 * 1024, session: null },
    connectionLost: true
  });
  assert.match(lostDuringDownload, /prefill\.loading\.downloadingImage/);
  assert.match(lostDuringDownload, /prefill\.loading\.connectionLost/);
});

test('lost OpenSessionAsync answer is recovered by GetStart within two questions', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const never = deferred();
  const created = sessionNamed('lost-answer-session', 'Active');
  let started = false;
  let getStartCalls = 0;
  const server = createCustomHubServer((srv, connection, _idx, method, args) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync') {
      started = true;
      return never.promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      getStartCalls += 1;
      if (getStartCalls === 1) {
        return Promise.resolve({ step: 'StartingContainer', downloadedBytes: null, session: null });
      }
      return Promise.resolve({ step: null, downloadedBytes: null, session: created });
    }
    if (method === 'SubscribeToSessionAsync') {
      srv.subscribed.push(args[0]);
      connection.deliver('SessionSubscribed', created);
      return Promise.resolve();
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    void page.shown.createSession(() => undefined);
    await page.settle();
    assert.equal(page.shown.isCreating, true);

    await tick(page, 3000);
    assert.equal(page.shown.start?.step, 'StartingContainer');

    await tick(page, 3000);
    assert.equal(page.shown.session?.id, created.id);
    assert.equal(page.shown.isCreating, false);
    assert.equal(page.shown.startResultLost, false);
    assert.deepEqual(server.subscribed, [created.id]);

    never.resolve({ session: created, stageKey: null, context: null });
    await page.settle();
    assert.deepEqual(server.subscribed, [created.id]);
    assert.equal(
      page.activityLog.filter((entry) => entry.message === 'prefill.log.sessionCreated').length,
      1
    );
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('two empty GetStart answers while OpenSessionAsync is silent end with startResultLost', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const never = deferred();
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync') return never.promise;
    if (method === 'GetStart') {
      return Promise.resolve({ step: null, downloadedBytes: null, session: null });
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    void page.shown.createSession(() => undefined);
    await page.settle();
    await tick(page, 3000);
    assert.equal(page.shown.startResultLost, false);
    assert.equal(page.shown.isCreating, true);

    await tick(page, 3000);
    assert.equal(page.shown.startResultLost, true);
    assert.equal(page.shown.isCreating, false);
    assert.equal(page.shown.start, null);
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('held calls rebuild after 30 s without waiting for stop and give up after 2 minutes', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const stoppedWithoutResolving = [];
  const server = createCustomHubServer((srv, connection, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync' || method === 'GetStart') return deferred().promise;
    return Promise.resolve(undefined);
  });
  const baseBuild = server.build;
  server.build = () => {
    const connection = baseBuild();
    connection.stop = () => {
      stoppedWithoutResolving.push(connection);
      return deferred().promise;
    };
    return connection;
  };

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      assert.equal(server.connections.length, 1);

      for (let elapsed = 0; elapsed < 40_000; elapsed += 1000) {
        await tick(page, 1000);
        if (server.connections.length >= 2) break;
      }
      assert.equal(server.connections.length, 2, 'did not rebuild after silent calls');
      assert.equal(stoppedWithoutResolving.length, 1);

      // A late close on the replaced connection must not change state.
      server.connections[0].closeFromServer();
      await page.settle();
      assert.equal(page.shown.isCreating, true);
      assert.equal(page.shown.hubConnectFailed, false);

      for (let elapsed = 0; elapsed < 120_000; elapsed += 5000) {
        await tick(page, 5000);
        if (page.shown.hubConnectFailed && !page.shown.isCreating) break;
      }
      assert.equal(page.shown.hubConnectFailed, true);
      assert.equal(page.shown.isCreating, false);
    });
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('phone suspend of 10 minutes asks GetStart once before giving up', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  let started = false;
  let shouldAnswer = true;
  let getStartCount = 0;
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync') {
      started = true;
      return deferred().promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      getStartCount += 1;
      if (shouldAnswer) {
        return Promise.resolve({ step: 'StartingContainer', downloadedBytes: null, session: null });
      }
      return deferred().promise;
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    void page.shown.createSession(() => undefined);
    await page.settle();

    // Jump the clock 10 minutes as a suspended phone waking up.
    mock.timers.setTime(Date.now() + 10 * 60 * 1000);
    await tick(page, 3000);
    assert.equal(getStartCount, 1);
    assert.equal(page.shown.hubConnectFailed, false);
    assert.equal(page.shown.isCreating, true);
    assert.equal(page.shown.start?.step, 'StartingContainer');

    // Second 10-minute jump where GetStart never answers gives up after asking once.
    shouldAnswer = false;
    mock.timers.setTime(Date.now() + 10 * 60 * 1000);
    await tick(page, 3000);
    assert.equal(getStartCount, 2);
    assert.equal(page.shown.hubConnectFailed, false);
    await tick(page, 10_000);
    assert.equal(page.shown.hubConnectFailed, true);
    assert.equal(page.shown.isCreating, false);
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('connection drop keeps card and activity log, recovers across failed rebuild and second drop', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const created = sessionNamed('recovered-session', 'Active');
  let started = false;
  let phase = 'downloading';
  let subscribeAttempts = 0;
  const server = createCustomHubServer((srv, connection, index, method, args) => {
    if (method === 'GetMySessions') {
      return Promise.resolve(phase === 'listed' ? [created] : []);
    }
    if (method === 'OpenSessionAsync') {
      started = true;
      return deferred().promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      if (phase === 'downloading') {
        return Promise.resolve({ step: 'DownloadingImage', downloadedBytes: 1024, session: null });
      }
      if (phase === 'starting') {
        return Promise.resolve({ step: 'StartingContainer', downloadedBytes: null, session: null });
      }
      return Promise.resolve({ step: null, downloadedBytes: null, session: created });
    }
    if (method === 'SubscribeToSessionAsync') {
      subscribeAttempts += 1;
      srv.subscribed.push(args[0]);
      if (subscribeAttempts === 1) {
        connection.state = 'Disconnected';
        return Promise.reject(new Error('Connection closed during subscribe'));
      }
      connection.deliver('SessionSubscribed', created);
      return Promise.resolve();
    }
    return Promise.resolve(undefined);
  });
  const baseBuild = server.build;
  let buildCount = 0;
  server.build = () => {
    const connection = baseBuild();
    buildCount += 1;
    if (buildCount === 2) {
      connection.start = () => Promise.reject(new Error('rebuild failed'));
    }
    return connection;
  };

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      await tick(page, 3000);
      assert.equal(page.shown.start?.step, 'DownloadingImage');

      const logBeforeDrop = page.activityLog.length;
      assert.ok(logBeforeDrop > 0);
      assert.ok(globalThis.prefillPageStorage.get(ACTIVITY_LOG_KEY));

      // Drop the connection; card and Activity Log stay.
      server.connections[0].closeFromServer();
      await page.settle();
      assert.equal(page.shown.isCreating, true);
      assert.equal(page.shown.isConnected, false);
      assert.equal(page.shown.createSessionError, null);
      assert.ok(page.activityLog.length >= logBeforeDrop);

      // First rebuild fails on the next poll; second rebuild connects and clears hubConnectFailed via GetStart.
      await tick(page, 3000);
      assert.equal(server.connections.length, 2);
      assert.equal(page.shown.isCreating, true);

      await tick(page, 3000);
      assert.equal(server.connections.length, 3);
      assert.equal(page.shown.hubConnectFailed, false);
      assert.equal(page.shown.isCreating, true);

      // Second drop during SubscribeToSessionAsync after GetMySessions lists the session keeps the card.
      phase = 'listed';
      await page.shown.retryConnection();
      await page.settle();
      assert.equal(subscribeAttempts, 1);
      assert.equal(page.shown.isCreating, true);
      assert.equal(page.shown.session, null);

      await page.shown.retryConnection();
      await page.settle();
      assert.equal(subscribeAttempts, 2);
      assert.equal(page.shown.session?.id, created.id);
      assert.equal(page.shown.isCreating, false);
      assert.equal(page.shown.createSessionError, null);
    });
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('reload during a running start opens the card and adopts once ready', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  const created = sessionNamed('reload-session', 'Active');
  let finished = false;
  const server = createCustomHubServer((srv, connection, _idx, method, args) => {
    if (method === 'GetMySessions') return Promise.resolve([]);
    if (method === 'GetStart') {
      return Promise.resolve(
        finished
          ? { step: null, downloadedBytes: null, session: created }
          : { step: 'StartingContainer', downloadedBytes: 2048, session: null }
      );
    }
    if (method === 'SubscribeToSessionAsync') {
      srv.subscribed.push(args[0]);
      connection.deliver('SessionSubscribed', created);
      return Promise.resolve();
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    assert.equal(page.shown.isInitializing, false);
    assert.equal(page.shown.isCreating, true);
    assert.equal(page.shown.start?.step, 'StartingContainer');
    assert.equal(page.shown.start?.downloadedBytes, 2048);

    finished = true;
    await tick(page, 3000);
    assert.equal(page.shown.session?.id, created.id);
    assert.equal(page.shown.isCreating, false);
    assert.deepEqual(server.subscribed, [created.id]);
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('reload whose first GetStart already names the session adopts immediately without polling', async () => {
  const created = sessionNamed('first-answer-session', 'Active');
  let getStartCalls = 0;
  const server = createCustomHubServer((srv, connection, _idx, method, args) => {
    if (method === 'GetMySessions') return Promise.resolve([]);
    if (method === 'GetStart') {
      getStartCalls += 1;
      return Promise.resolve({ step: null, downloadedBytes: null, session: created });
    }
    if (method === 'SubscribeToSessionAsync') {
      srv.subscribed.push(args[0]);
      connection.deliver('SessionSubscribed', created);
      return Promise.resolve();
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    assert.equal(getStartCalls, 1);
    assert.equal(page.shown.session?.id, created.id);
    assert.equal(page.shown.isCreating, false);
    assert.deepEqual(server.subscribed, [created.id]);
  } finally {
    leavePage(page);
  }
});

test('a connection refused before the server answered anything ends the start at once', async () => {
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve([]);
    if (method === 'OpenSessionAsync') return deferred().promise;
    if (method === 'GetStart') return deferred().promise;
    return Promise.resolve(undefined);
  });
  // Fail the mount-time GetMySessions lookup so the connection is not in acceptedConnectionRef.
  const baseBuild = server.build;
  server.build = () => {
    const connection = baseBuild();
    const originalInvoke = connection.invoke;
    connection.invoke = (method, ...args) => {
      if (method === 'GetMySessions') return Promise.reject(new Error('not accepted'));
      return originalInvoke(method, ...args);
    };
    return connection;
  };

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      assert.equal(page.shown.isCreating, true);

      server.connections.at(-1).closeFromServer();
      await page.settle();
      assert.equal(page.shown.hubConnectFailed, true);
      assert.equal(page.shown.isCreating, false);
      assert.equal(page.shown.start, null);
    });
  } finally {
    leavePage(page);
  }
});

test('NetworkStatusSection draws Checking the network without diagnostics', () => {
  const html = renderToStaticMarkup(React.createElement(NetworkStatusSection, {}));
  assert.match(
    html,
    /class="flex items-center gap-2 min-h-6 w-full sm:w-auto text-sm text-themed-muted"/
  );
  assert.match(
    html,
    /<span class="status-dot info" aria-hidden="true"><\/span>prefill\.network\.checking/
  );
  const panel = readFileSync(PANEL_PATH, 'utf8');
  assert.match(
    panel,
    /\(signalR\.session\.networkDiagnostics \|\| signalR\.session\.status === 'Active'\) && \(\s*<NetworkStatusSection diagnostics=\{signalR\.session\.networkDiagnostics\} \/>/
  );
});

test('PrefillPanel queues ClearCacheAsync and GetSelectedAppsStatusAsync on hubCommandTurnRef', () => {
  const panel = readFileSync(PANEL_PATH, 'utf8');
  assert.doesNotMatch(panel, /\binSelectionTurn\b/);
  assert.match(panel, /const takeTurn = <T,>/);
  assert.match(panel, /const hubCommandTurnRef = useRef<Promise<void>>\(Promise\.resolve\(\)\);/);
  assert.match(panel, /takeTurn\(hubCommandTurnRef,/);
  assert.match(panel, /takeTurn\(selectionTurnRef,/);
});

test('hanging connection tries give up at 120 s and ignore a late connect success', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  let started = false;
  let silent = false;
  let lateResolve = null;
  const lateStopped = [];
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync') {
      started = true;
      return deferred().promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      if (silent) return deferred().promise;
      return Promise.resolve({ step: 'DownloadingImage', downloadedBytes: 4096, session: null });
    }
    return Promise.resolve(undefined);
  });
  const baseBuild = server.build;
  server.build = () => {
    const connection = baseBuild();
    const index = server.connections.length;
    if (index >= 2) {
      let stopped = 0;
      const hang = new Promise((resolve) => {
        if (index === 2) {
          lateResolve = resolve;
        } else {
          // Mirrors SignalR's default 100 s negotiate wait that ignores stop() until it settles.
          setTimeout(() => resolve(), 100_000);
        }
      });
      connection.start = () => hang;
      connection.stop = async () => {
        stopped += 1;
        lateStopped.push({ index, stopped });
        connection.state = 'Disconnected';
      };
    }
    return connection;
  };

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      await tick(page, 3000);
      assert.equal(page.shown.start?.step, 'DownloadingImage');

      const startedSilence = Date.now();
      silent = true;
      server.connections[0].closeFromServer();
      await page.settle();
      assert.equal(page.shown.isConnected, false);

      let endedAt = null;
      for (let elapsed = 1000; elapsed <= 140_000; elapsed += 1000) {
        await tick(page, 1000);
        if (page.shown.hubConnectFailed && !page.shown.isCreating && !page.shown.isInitializing) {
          endedAt = Date.now() - startedSilence;
          break;
        }
      }
      assert.ok(endedAt !== null, 'did not give up within 140 s when connection tries hung');
      assert.ok(endedAt <= 123_000, `expected give-up by 123 s, got ${endedAt} ms`);
      assert.ok(
        lateStopped.some((entry) => entry.index === 2),
        'hung connection #2 was not stopped'
      );

      lateResolve();
      await page.settle();
      assert.equal(page.shown.hubConnectFailed, true);
      assert.equal(page.shown.isConnected, false);
      assert.equal(page.shown.isCreating, false);
      assert.equal(server.connections[1].state, 'Disconnected');
      assert.equal(page.shown.hubConnection.current, null);
    });
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('accepted silent connection turns on connectionLost after two unanswered polls and gives up at 120 s', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  let started = false;
  let mode = 'answer';
  let slowAnswer = null;
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') {
      return mode === 'silent' ? deferred().promise : Promise.resolve(srv.listed);
    }
    if (method === 'OpenSessionAsync') {
      started = true;
      return deferred().promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      if (mode === 'answer') {
        return Promise.resolve({ step: 'DownloadingImage', downloadedBytes: 4096, session: null });
      }
      if (mode === 'slow') {
        slowAnswer = deferred();
        return slowAnswer.promise;
      }
      return deferred().promise;
    }
    return Promise.resolve(undefined);
  });

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      await tick(page, 3000);
      assert.equal(page.shown.start?.step, 'DownloadingImage');
      assert.equal(page.shown.isConnected, true);

      // One slow answer (5 s) does not flip connectionLost on.
      mode = 'slow';
      await tick(page, 3000);
      await tick(page, 5000);
      assert.equal(page.shown.isConnected, true);
      slowAnswer.resolve({ step: 'DownloadingImage', downloadedBytes: 8192, session: null });
      await page.settle();
      assert.equal(page.shown.isConnected, true);

      // Silence starts now; 1st timed-out poll keeps isConnected true, 2nd flips it false and stays false across rebuilds.
      const startedSilence = Date.now();
      mode = 'silent';
      let lostAt = null;
      let endedAt = null;
      for (let elapsed = 1000; elapsed <= 140_000; elapsed += 1000) {
        await tick(page, 1000);
        const now = Date.now() - startedSilence;
        if (lostAt === null && !page.shown.isConnected) {
          lostAt = now;
        }
        if (page.shown.hubConnectFailed && !page.shown.isCreating && !page.shown.isInitializing) {
          endedAt = now;
          break;
        }
        assert.equal(
          page.shown.isCreating,
          true,
          `card left creating state early at ${now} ms (isInitializing=${page.shown.isInitializing})`
        );
        assert.equal(page.shown.start?.step, 'DownloadingImage');
        if (lostAt !== null) {
          assert.equal(
            page.shown.isConnected,
            false,
            `connectionLost flickered off at ${now} ms before any call answered`
          );
        }
      }
      assert.ok(lostAt !== null, 'connectionLost never turned on during silent accepted socket');
      assert.ok(
        lostAt >= 20_000,
        `expected one slow/unanswered call before connectionLost, got ${lostAt} ms`
      );
      assert.ok(endedAt !== null, 'did not give up within 140 s');
      assert.ok(endedAt <= 123_000, `expected give-up by 123 s, got ${endedAt} ms`);
    });
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('refused connections give up at 120 s while keeping the last step title', async () => {
  mock.timers.enable({ apis: ['setTimeout', 'setInterval', 'Date'] });
  let started = false;
  const server = createCustomHubServer((srv, _conn, _idx, method) => {
    if (method === 'GetMySessions') return Promise.resolve(srv.listed);
    if (method === 'OpenSessionAsync') {
      started = true;
      return deferred().promise;
    }
    if (method === 'GetStart') {
      if (!started) return Promise.resolve({ step: null, downloadedBytes: null, session: null });
      return Promise.resolve({ step: 'DownloadingImage', downloadedBytes: 4096, session: null });
    }
    return Promise.resolve(undefined);
  });
  const baseBuild = server.build;
  server.build = () => {
    const connection = baseBuild();
    if (server.connections.length >= 2) {
      connection.start = () => Promise.reject(new Error('refused'));
    }
    return connection;
  };

  const page = await mountPage(server);
  try {
    await quietConsole(async () => {
      void page.shown.createSession(() => undefined);
      await page.settle();
      await tick(page, 3000);
      assert.equal(page.shown.start?.step, 'DownloadingImage');

      const startedSilence = Date.now();
      server.connections[0].closeFromServer();
      await page.settle();
      assert.equal(page.shown.isConnected, false);

      let endedAt = null;
      for (let elapsed = 1000; elapsed <= 140_000; elapsed += 1000) {
        await tick(page, 1000);
        if (page.shown.hubConnectFailed && !page.shown.isCreating && !page.shown.isInitializing) {
          endedAt = Date.now() - startedSilence;
          break;
        }
        assert.equal(page.shown.start?.step, 'DownloadingImage');
      }
      assert.ok(endedAt !== null && endedAt >= 120_000 && endedAt <= 123_000, `got ${endedAt} ms`);
    });
  } finally {
    mock.timers.reset();
    leavePage(page);
  }
});

test('refused starts show the reason to admins and guests once, with Retry only when retryable', async () => {
  const panel = readFileSync(PANEL_PATH, 'utf8');
  assert.doesNotMatch(panel, /!isAdmin && signalR\.createSessionError/);
  assert.match(panel, /signalR\.createSessionErrorRetryable/);
  assert.match(
    panel,
    /signalR\.createSessionErrorRetryable \? \(\s*<ErrorBlock[\s\S]*?message=\{signalR\.createSessionError\}/
  );

  for (const [stageKey, context, expectedRetryable] of [
    ['errors.prefill.imageStillDownloading', { image: 'ghcr.io/example/steam:latest' }, true],
    [
      'errors.prefill.imageDownloadFailed',
      { image: 'ghcr.io/example/steam:latest', registry: 'ghcr.io' },
      true
    ],
    ['errors.prefill.banned', {}, false]
  ]) {
    const shown = [];
    const retryable = [];
    const notified = [];
    const logged = [];
    const noop = () => undefined;
    const create = bindLifted(
      liftHookCallback(
        'src/components/features/prefill/hooks/usePrefillSignalR.ts',
        'useCallback',
        "'OpenSessionAsync'"
      ),
      {
        addLog: (_type, message) => logged.push(message),
        t: (key, values) => `${key}:${JSON.stringify(values ?? {})}`,
        ApiService: { mockMode: false },
        setHubConnectFailed: noop,
        setIsCreating: noop,
        setCreateSessionError: (message) => shown.push(message),
        setCreateSessionErrorRetryable: (value) => retryable.push(value),
        NON_RETRYABLE_CREATE_STAGE_KEYS: new Set([
          'errors.prefill.banned',
          'errors.prefill.accessEnded',
          'errors.prefill.sessionStopped'
        ]),
        setStart: noop,
        setStartResultLost: noop,
        startGenerationRef: { current: 0 },
        startFollowingRef: { current: false },
        startStopPollingRef: { current: false },
        startEmptyCountRef: { current: 0 },
        followStart: noop,
        stopStartTracking: noop,
        takeCreatedSession: async () => undefined,
        acceptedConnectionRef: { current: null },
        hubConnection: {
          current: {
            state: 'Connected',
            invoke: async () => ({ session: null, stageKey, context })
          }
        },
        connectToHub: async () => null,
        notifyError: (message) => notified.push(message),
        HubConnectionState: { Connected: 'Connected' }
      }
    );
    await create(noop);
    const expectedText = `${stageKey}:${JSON.stringify(context)}`;
    assert.deepEqual(shown, [null, expectedText]);
    assert.deepEqual(retryable, [true, expectedRetryable]);
    assert.deepEqual(notified, [], 'refusal reason should not duplicate in the notice bar');
    assert.ok(logged.includes(expectedText));
  }
});
