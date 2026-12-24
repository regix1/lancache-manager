import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { group, mountClients } from './clients-page.mjs';
import { heldPage, hookStore, loadLifecycle, mount, quietConsole } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, inert, ofType, withStubs } from './component-tree.mjs';
import { prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import { openTab } from './tab-page.mjs';
import {
  bindLifted,
  liftConstArrow,
  make,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

/**
 * A read that fails after the page has loaded draws its error box and takes nothing else away: the
 * open pane, page or dialog stays where it is, with what was typed in it.
 */

const ADDRESS = '10.0.0.6';
const DOWN = 'The connection is down';
const useTranslation = () => ({ t: (key) => key });
const boxTitles = (page) =>
  page.of(page.stubFor('ErrorBlock')).map((entry) => entry.props.title.split('.').at(-1));

test('the first nickname being typed outlives a failed nickname read', async () => {
  const page = mountClients();
  await page.settle();
  page.footButton().onClick();
  await page.settle();
  await page.typeNickname('Den');
  page.nicknames.error = DOWN;
  await page.settle();
  assert.equal(page.of(page.components.ClientPane).length, 1, 'the new entry was removed');
  assert.equal(page.nicknameInput().value, 'Den');
  assert.deepEqual(boxTitles(page), ['failedToLoadNicknames']);
});

test('Retry of a failed rule read keeps the pane while the read is out', async () => {
  const page = mountClients({ groups: [group(1, 'Den', [ADDRESS])], knownIps: [ADDRESS] });
  await page.settle();
  await page.typeNickname('Study');
  page.api.getStatsExclusions = async () => {
    throw new Error(DOWN);
  };
  await page.deliver('DownloadsRefresh');
  assert.deepEqual(boxTitles(page), ['failedToLoadExcluded']);
  page.api.getStatsExclusions = () => new Promise(() => undefined);
  void page.of(page.stubFor('ErrorBlock'))[0].props.onRetry();
  await page.settle();
  assert.equal(page.of(page.stubFor('ErrorBlock'))[0].props.retrying, true);
  assert.equal(page.of(page.components.ClientPane).length, 1, 'Retry removed the pane');
  assert.equal(page.nicknameInput().value, 'Study');
});

test('a nickname created while its reload fails opens with its name once the list is read', async () => {
  const page = mountClients({ knownIps: [ADDRESS] });
  await page.settle();
  await page.typeNickname('Den');
  const made = group(100, 'Den', [ADDRESS]);
  page.groupWrites.createClientGroup = async () => {
    page.nicknames.error = DOWN;
    return { status: 'created', ...made, rejectedIps: [] };
  };
  await page.settle();
  await page.save();
  assert.equal(page.of(page.stubFor('PaneSkeleton')).length, 1, 'the pane does not wait');
  page.nicknames.groups = [made];
  page.nicknames.error = null;
  await page.settle();
  assert.equal(page.nicknameInput().value, 'Den');
  assert.equal(page.saveBar().dirty, false, 'the stored nickname reads as unsaved');
});

const GROUPS = 'src/contexts/ClientGroupContext.tsx';

/** The nickname context for `viewer`, its reads held. */
const mountNicknames = (viewer) => {
  const { hooks, draw, unmount } = hookStore();
  const mock = { mockMode: false };
  let reconnect;
  let page;
  class ApiError extends Error {}
  const Groups = make(
    GROUPS,
    'ClientGroupProvider',
    withStubs(GROUPS, {
      React: { ...React, ...hooks },
      ...hooks,
      ApiError,
      useAuth: () => viewer,
      useDefaultGuestPreferences: () => ({ prefs: { showClientNicknames: true } }),
      useMockMode: () => mock,
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: (_connected, refetch) => {
        reconnect = refetch;
      },
      useManagerLoading: make('src/hooks/useManagerLoading.ts', 'useManagerLoading', hooks),
      useLoadLifecycle: loadLifecycle(hooks),
      useTimeoutCallback: () => () => undefined,
      MockDataService: { generateMockClientGroups: () => [group(9, 'Made up', [ADDRESS])] },
      ApiService: { getClientGroups: (...args) => page.held('nicknames')(...args) },
      ClientGroupContext: { Provider: inert('ClientGroupContext') }
    })
  );
  const shown = () => draw(() => Groups({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return { ...page, shown, mock, reconnect: () => reconnect(), ApiError };
};
const failRead = async (page, error) => {
  page.reads.shift().reject(error);
  await page.settle();
};

test('the nickname list counts as loaded from its first read until it is dropped', async () => {
  await quietConsole(async () => {
    const page = mountNicknames({ authMode: 'authenticated', isLoading: false });
    await page.settle();
    assert.equal(page.shown().loaded, false);
    await page.answer([page.reads[0]], []);
    page.reconnect();
    await page.settle();
    await failRead(page, new Error(DOWN));
    assert.deepEqual([page.shown().loaded, page.shown().error], [true, DOWN], 'an empty list');

    page.mock.mockMode = true;
    await page.settle();
    page.mock.mockMode = false;
    await page.settle();
    await failRead(page, new Error(DOWN));
    assert.equal(page.shown().loaded, false, 'the generated groups count as the loaded list');

    const guest = mountNicknames({ authMode: 'guest', isLoading: false });
    await guest.settle();
    await guest.answer([guest.reads[0]], [group(1, 'Den', [ADDRESS])]);
    guest.reconnect();
    await guest.settle();
    await failRead(guest, Object.assign(new guest.ApiError(DOWN), { kind: 'forbidden' }));
    assert.equal(guest.shown().loaded, false, 'a list the server took away counts as loaded');
  });
});

test('the Prefill page stays mounted when a later Docker check fails', () => {
  const PrefillPanel = () => null;
  const ErrorBlock = () => null;
  const Alert = () => null;
  const places = (isDockerAvailable, dockerLoadError) => {
    const { children } = bindLifted(
      liftConstArrow('src/App.tsx', 'renderContent'),
      {
        React,
        PrefillPanel,
        ErrorBlock,
        Alert,
        shownTab: 'prefill',
        isDockerAvailable,
        dockerLoadError,
        isBanned: false,
        refreshDockerStatus: () => undefined,
        t: (key) => key
      },
      { jsx: typescript.JsxEmit.React }
    )().props;
    const place = (type) =>
      [children]
        .flat()
        .findIndex((child) => elementsIn(child).some((element) => element.type === type));
    return { page: place(PrefillPanel), box: place(ErrorBlock), missing: place(Alert) };
  };
  const loaded = places(true, null);
  const failed = places(true, DOWN);
  assert.notEqual(failed.page, -1, 'the failed check removed the page');
  assert.equal(failed.page, loaded.page, 'the page moved, so it is mounted again');
  assert.ok(failed.box !== -1 && failed.box < failed.page, 'the box is not above the page');
  const neverSeen = places(false, DOWN);
  assert.deepEqual([neverSeen.page, neverSeen.missing], [-1, -1], 'only the box is drawn');
  assert.notEqual(neverSeen.box, -1);
});

test(
  'the failed Docker check sits one gap above the Prefill home and an open session',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const views = [
        { view: 'home', shown: '.prefill-home', results: { GetMySessions: [] } },
        { view: 'session', shown: '.prefill-log-card' }
      ];
      const gaps = [];
      for (const width of [390, 1440]) {
        for (const { view, shown, results } of views) {
          const serve = server(prefillAnswers());
          let dockerDown = false;
          const route = steamHubRoute((request) => {
            const { pathname } = new URL(request.request().url());
            return dockerDown && pathname === '/api/system/permissions'
              ? request.fulfill({ status: 500, json: { error: DOWN } })
              : serve(request);
          }, results);
          const { context, page, hub } = await openTab(browser, {
            width,
            language: 'en',
            stored: { 'lancache-selected-service': 'steam' },
            route,
            tab: 'prefill',
            shown
          });
          try {
            // A reconnect asks for the Docker status again.
            dockerDown = true;
            hub.drop();
            const title = page.getByText(translator('en')('app.prefill.dockerCheckFailed'));
            await title.waitFor();
            await page.evaluate(settle);
            const gap = await page.evaluate(() => {
              const container = globalThis.document.querySelector('.app-content-area > .container');
              const after = container.nextElementSibling;
              const top = parseFloat(globalThis.getComputedStyle(after).paddingTop);
              const boxFoot = container.firstElementChild.getBoundingClientRect().bottom;
              return Math.round(after.getBoundingClientRect().top + top - boxFoot);
            });
            gaps.push(`${view} at ${width}: ${gap}`);
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(gaps, [
        'home at 390: 16',
        'session at 390: 16',
        'home at 1440: 24',
        'session at 1440: 24'
      ]);
    })
);

const STEAM = 'src/components/features/management/steam';

test('an open Steam sign-in dialog outlives a failed Steam status read', () => {
  const steam = {
    steamAuthMode: 'anonymous',
    username: '',
    isLoading: false,
    error: null,
    access: { canManage: true, canSignIn: true },
    refreshSteamAuth: async () => undefined
  };
  const given = { useTranslation, useSteamAuth: () => steam };
  const card = mount(`${STEAM}/SteamIntegrationCard.tsx`, 'SteamIntegrationCard', {
    ...given,
    useSteamWebApiStatus: () => ({ status: null, loading: false, error: null })
  });
  const manager = mount(`${STEAM}/SteamLoginManager.tsx`, 'SteamLoginManager', {
    ...given,
    storage: { getItem: () => null, setItem: () => undefined },
    useAuth: () => ({ accountId: 'a', sessionId: 'a', authMode: 'authenticated' }),
    useSteamAuthentication: () => ({ state: {}, actions: {}, loginDeadline: null })
  });
  const managerPlace = () =>
    card
      .draw({ authMode: 'authenticated', mockMode: false })
      .props.children.findIndex((child) => child?.type?.name === 'SteamLoginManager');
  const drawManager = () => manager.draw({ authMode: 'authenticated', mockMode: false });
  const dialogOpen = () => ofType(drawManager(), 'SteamAuthModal')[0].props.opened;

  drawManager();
  buttonLabeled(drawManager(), 'management.steamAuth.accountLogin').props.onClick();
  assert.equal(dialogOpen(), true);
  const place = managerPlace();
  Object.assign(steam, { error: DOWN, access: null });
  assert.equal(managerPlace(), place, 'the failed read removed the dialog with its owner');
  assert.equal(dialogOpen(), true, 'the failed read closed the dialog');
  assert.equal(
    buttonLabeled(drawManager(), 'management.steamAuth.accountLogin'),
    undefined,
    'an unread status is drawn as signed out'
  );
});
