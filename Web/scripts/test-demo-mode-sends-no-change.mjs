import assert from 'node:assert/strict';
import { relative } from 'node:path';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { hookStore, quietConsole } from './component-hooks.mjs';
import { featureTree } from './component-tree.mjs';
import { openDemo } from './downloads-demo.mjs';
import { prefillAnswers, session, steamHubRoute } from './prefill-page.mjs';
import { location, normalizePath, repository, sourceFiles } from './source-contracts.mjs';
import { openTab, showing, showTab } from './tab-page.mjs';
import {
  bindLifted,
  collectNodes,
  compileTree,
  englishI18n,
  moduleUrl,
  parseSource,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

/**
 * Demo Mode shows made-up rows and says that API actions are disabled, so a request that changes
 * something on the server does not leave the page while it is on. The rule is read over every
 * changing request the source holds: each method of the API service, each direct `fetch` elsewhere,
 * and each method of the sign-in service. Signing in and out, the presence report, a person's own
 * display settings and the POST requests that only read still go out. The provider that holds the
 * mode, both services and everything they import are the shipped modules, compiled as one graph, and
 * `fetch` is a stand-in that records what is sent.
 */

const MOCK_MODE = 'src/contexts/MockModeContext.tsx';
const API = 'src/services/api.service.ts';
const AUTH = 'src/services/auth.service.ts';
const CHANGING = /^(POST|PUT|PATCH|DELETE)$/;
const CHANGING_OPTION = /\bmethod:[^,}]*'(POST|PUT|PATCH|DELETE)'/;

const PLAIN_SIZE_READ = '/api/cache/size';

/** API service methods that send a POST and still work in Demo Mode. */
const SENT_BY_API = [
  // They only read.
  'getBatchDownloadEvents',
  'getDownloadsByIds',
  'getPrefillCacheStatus',
  'resolveClientAddresses',
  'testStatusCheckDomain',
  // The presence report's client details.
  'updateOwnClientInfo'
];
/** They try a value without storing it, so either answer keeps the rule. */
const STORES_NOTHING = ['testSteamApiKey', 'validateMigrationConnection'];
/** Files outside the services whose one changing request still works: presence, own display settings. */
const SENT_BY_FILES = ['src/hooks/useActivityTracker.ts', 'src/services/preferences.service.ts'];
/** The sign-in service's requests, with the arguments the pages pass. */
const SIGN_IN = {
  login: ['key', 'alice', 'secret'],
  startOidc: ['key'],
  startLogin: ['company', 'key'],
  startGuestSession: [],
  logout: []
};
const ACCESS_CHANGES = {
  configureAccess: [{ mode: 'apiKeyOnly', apiKey: 'key', acknowledgeUnauthenticated: false }],
  setMainAdminPassword: ['key', 'alice', 'secret'],
  removeLoginService: ['company', 'key']
};

const aliases = {
  ...Object.fromEntries(
    ['SteamIcon', 'EpicIcon', 'BlizzardIcon', 'RiotIcon', 'XboxIcon'].map((name) => [
      `@components/ui/${name}`,
      moduleUrl(`export const ${name} = () => null;`)
    ])
  ),
  '@/i18n': englishI18n,
  // They read the page's DOM events and cookie; this test has no page.
  '@/utils/userInteractionTracker': moduleUrl(
    'export const hasRecentUserInteraction = () => false;'
  ),
  '@/utils/antiforgery': moduleUrl('export const antiforgeryHeaders = () => ({});')
};

/** Reads as text wherever a request puts it, and as itself wherever the code calls or opens it. */
const standIn = () =>
  new Proxy(() => undefined, {
    get: (_target, name) => {
      if (name === Symbol.toPrimitive || name === 'toJSON') return () => 'value';
      return name === 'then' || name === Symbol.iterator ? undefined : standIn();
    },
    apply: () => standIn()
  });

/** A value for `name`: a parameter of an API service method, or a name a direct request reads. */
const valueOf = (name) => {
  if (name.endsWith('_MS')) return 60_000;
  if (name === 'signal') return new AbortController().signal;
  if (/^(service|platform)$/.test(name)) return 'steam';
  return name.endsWith('Ids') ? [1] : standIn();
};

/** Each method of the API service whose own request changes something, as a call. */
const apiRequests = (ApiService) => {
  const sourceFile = parseSource(API);
  return collectNodes(
    sourceFile,
    (node) =>
      typescript.isMethodDeclaration(node) &&
      node.body !== undefined &&
      CHANGING_OPTION.test(node.body.getText(sourceFile))
  ).map((node) => {
    const name = node.name.getText(sourceFile);
    const values = node.parameters.map((parameter) => valueOf(parameter.name.getText(sourceFile)));
    return { name, stays: SENT_BY_API.includes(name), send: () => ApiService[name](...values) };
  });
};

/** Each direct changing `fetch` of the app outside the two services, run as it stands in its file. */
const directRequests = (ApiService) =>
  sourceFiles()
    .map(({ file }) => normalizePath(relative(repository, file)))
    .filter((file) => file.startsWith('Web/'))
    .map((file) => file.slice('Web/'.length))
    .filter((file) => file !== API && file !== AUTH)
    .flatMap((file) => {
      const sourceFile = parseSource(file);
      return collectNodes(
        sourceFile,
        (node) =>
          typescript.isCallExpression(node) &&
          node.expression.getText(sourceFile) === 'fetch' &&
          CHANGING_OPTION.test(node.getText(sourceFile))
      ).map((node) => ({
        name: location(sourceFile, node),
        stays: SENT_BY_FILES.includes(file),
        send: bindLifted(`async () => ${node.getText(sourceFile)}`, { ApiService }, {}, valueOf)
      }));
    });

const accessRequests = (authService) =>
  [SIGN_IN, ACCESS_CHANGES].flatMap((calls) =>
    Object.entries(calls).map(([name, values]) => ({
      name: `auth.service ${name}`,
      stays: calls === SIGN_IN,
      send: () => authService[name](...values)
    }))
  );

/** Was a changing request or the plain cache size read sent while `send` ran, refused or not. */
const sends = async (t, send) => {
  const sent = [];
  const stub = t.mock.method(globalThis, 'fetch', async (url, options = {}) => {
    if (CHANGING.test(options.method ?? 'GET') || url === PLAIN_SIZE_READ) sent.push(url);
    return new Response('{}', { headers: { 'Content-Type': 'application/json' } });
  });
  try {
    await quietConsole(async () => {
      try {
        await send();
      } catch {
        // A refused request may throw; what counts is what was sent.
      }
    });
  } finally {
    stub.mock.restore();
  }
  return sent.length > 0;
};

test('with Demo Mode on, no request that changes something leaves the page, and the others still do', async (t) => {
  const { default: ApiService } = await import(await compileTree(`../${API}`, aliases));
  const { default: authService } = await import(await compileTree(`../${AUTH}`, aliases));
  const { hooks, draw } = hookStore();
  const { Root } = await featureTree(
    MOCK_MODE,
    'MockModeProvider',
    { React: { ...React, ...hooks }, ...hooks },
    aliases
  );
  const mode = () => draw(() => Root({ children: null })).props.value;
  const switchTo = (on) => {
    mode().setMockMode(on);
    assert.equal(mode().mockMode, on, 'the switch did not move');
  };

  const families = {
    'API service methods': apiRequests(ApiService),
    'direct requests': directRequests(ApiService),
    'sign-in service methods': accessRequests(authService)
  };
  for (const [family, members] of Object.entries(families))
    assert.ok(
      members.some(({ stays }) => stays) && members.some(({ stays }) => !stays),
      `the scan found no ${family} to judge`
    );
  const requests = Object.values(families).flat();
  // Only its forced form, a POST, starts a scan.
  requests.push({
    name: 'getCacheSize, plain',
    stays: true,
    send: () => ApiService.getCacheSize()
  });
  const unsent = async () => {
    const names = [];
    for (const { name, send } of requests) if (!(await sends(t, send))) names.push(name);
    return names;
  };

  mode();
  assert.deepEqual(await unsent(), [], 'with Demo Mode off these requests were not sent');

  switchTo(true);
  const stopped = await unsent();
  const judged = requests.filter(({ name }) => !STORES_NOTHING.includes(name));
  assert.deepEqual(
    judged.filter(({ name, stays }) => stays && stopped.includes(name)).map(({ name }) => name),
    [],
    'Demo Mode stopped requests that have to keep working'
  );
  const leaked = judged.filter(({ name, stays }) => !stays && !stopped.includes(name));
  assert.deepEqual(
    leaked.map(({ name }) => name),
    [],
    `Demo Mode is on and ${leaked.length} changing requests still went to the server`
  );

  switchTo(false);
  assert.deepEqual(await unsent(), [], 'with Demo Mode off again these requests were not sent');
});

/** The Prefill page's hub calls that change something, each with the button that sends it. */
const HUB_CHANGES = {
  OpenSessionAsync: { sessions: [], button: 'prefill.home.startSession' },
  ClearCacheAsync: { sessions: [session()], button: 'prefill.commands.clear-temp.label' }
};

test(
  'with Demo Mode on, the Prefill page opens no session and clears no cache over its live connection',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const t = translator('en');
    const stored = { 'lancache-selected-service': 'steam' };
    const called = { off: [], on: [] };
    await withBrowser(async (browser) => {
      for (const demo of ['off', 'on'])
        for (const [method, { sessions, button }] of Object.entries(HUB_CHANGES)) {
          const route = steamHubRoute(server(prefillAnswers()), {
            GetMySessions: sessions,
            get [method]() {
              called[demo].push(method);
              return { success: true, stageKey: null, session: session() };
            }
          });
          const shown = '.prefill-home, .prefill-log-card';
          const { context, page } =
            demo === 'on'
              ? await openDemo(browser, { width: 1440, route, stored })
              : await openTab(browser, {
                  width: 1440,
                  language: 'en',
                  stored,
                  route,
                  tab: 'prefill',
                  shown
                });
          try {
            if (demo === 'on') await showTab(page, 'prefill', showing(page, shown));
            const control = page.getByRole('button', { name: t(button) }).first();
            await control.waitFor({ timeout: 5000 }).catch(() => undefined);
            // A button drawn off, or not drawn, is one way to send nothing.
            if ((await control.count()) > 0 && (await control.isEnabled())) {
              await control.click();
              await page.evaluate(settle);
            }
          } finally {
            await context.close();
          }
        }
    });
    assert.deepEqual(called.off, Object.keys(HUB_CHANGES), 'with Demo Mode off a call is missing');
    assert.deepEqual(called.on, [], 'Demo Mode is on and these calls still went to the server');
  }
);
