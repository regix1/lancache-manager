import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { hookStore, turn as settle } from './component-hooks.mjs';
import { elementsIn, inert } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { bindLifted, liftConstArrow, liftHookCallback } from './transpile-module.mjs';

/**
 * When the guest defaults fail to load, the Guest access pane shows the failure with a Retry above the
 * guest settings. Clicking Retry must leave what is on screen in place until the new answer arrives:
 * the shipped loader runs against reads the test holds open, and the shipped pane is rendered from the
 * state the loader leaves behind after each step.
 */

const USERS = 'src/components/features/user/UserTab.tsx';
const LOAD_FAILURE = 'The server could not be reached.';

/** Stands in for the guest settings, whose props a test reads. */
const GuestSettings = () => React.createElement('form', null, 'guest settings');

/** Stands in for the box that keeps the settings hidden, under the loading picture, while it waits. */
const HeldPane = ({ waiting, children }) =>
  React.createElement('div', null, waiting ? 'loading skeleton' : children);

/** The Users screen's guest-defaults state, its shipped loader, and the shipped Guest access pane. */
const guestAccessScreen = () => {
  const state = {
    guestDuration: null,
    guestModeLocked: false,
    defaultGuestTheme: 'dark-default',
    defaultGuestRefreshRate: 'STANDARD',
    guestRefreshRateLocked: true,
    availableThemes: [],
    guestDefaultsError: null,
    guestDefaultsLoaded: false,
    loadingGuestDefaults: false
  };
  const setter = (key) => (next) => {
    state[key] = typeof next === 'function' ? next(state[key]) : next;
  };
  let answers = deferred();
  /** Every read of one load waits on the same answer, which the test gives or refuses. */
  const read = (value) => answers.promise.then(() => value);
  const loadGuestDefaults = bindLifted(
    liftHookCallback(USERS, 'useCallback', 'getGuestSessionDuration'),
    {
      guestDefaultsRequestRef: { current: 0 },
      guestDefaultPushesRef: {
        current: { duration: 0, guestLock: 0, theme: 0, refreshRate: 0, refreshRateLock: 0 }
      },
      ApiService: {
        // Each stored value differs from the one the page starts at.
        getGuestConfig: () => read({ isLocked: true }),
        getGuestSessionDuration: () => read({ durationHours: 6, source: 'ui' }),
        getGuestThemePreference: () => read({ themeId: 'light-default' }),
        getDefaultGuestRefreshRate: () => read({ refreshRate: 'LIVE', locked: false })
      },
      themeService: {
        loadThemes: () =>
          read({ themes: [{ meta: { id: 'dark-default', name: 'Dark' } }], loadError: null })
      },
      setGuestDuration: setter('guestDuration'),
      setGuestModeLocked: setter('guestModeLocked'),
      setDefaultGuestTheme: setter('defaultGuestTheme'),
      setDefaultGuestRefreshRate: setter('defaultGuestRefreshRate'),
      setGuestRefreshRateLocked: setter('guestRefreshRateLocked'),
      setAvailableThemes: setter('availableThemes'),
      setGuestDefaultsError: setter('guestDefaultsError'),
      setGuestDefaultsLoaded: setter('guestDefaultsLoaded'),
      setLoadingGuestDefaults: setter('loadingGuestDefaults'),
      getErrorMessage: (error) => error.message
    }
  );
  const paneSource = liftConstArrow(USERS, 'guestAccessPane');
  /** What the screen draws from the current state, the settings themselves as a plain form. */
  const elements = () => {
    const pane = bindLifted(
      paneSource,
      {
        React,
        t: (key) => key,
        ...state,
        loadGuestDefaults,
        ErrorBlock: ({ message, retryLabel }) =>
          React.createElement(
            'section',
            null,
            `error: ${message}`,
            React.createElement('button', null, retryLabel)
          ),
        GuestConfiguration: GuestSettings,
        HeldPane,
        handleUpdateDuration: () => undefined,
        handleToggleGuestLock: () => undefined,
        sessionsState: { loaded: true, reload: async () => undefined },
        guestSessions: [],
        handleUpdateGuestTheme: () => undefined,
        handleUpdateGuestRefreshRate: () => undefined,
        handleUpdateGuestRefreshRateLock: () => undefined
      },
      { jsx: ts.JsxEmit.React }
    );
    return pane();
  };
  /** The pane's markup as the screen draws it from the current state. */
  const render = () => renderToStaticMarkup(elements());
  /** Ends the reads now out: answered, or refused with `error`. */
  const answer = async (error = null) => {
    if (error === null) answers.resolve();
    else answers.reject(error);
    answers = deferred();
    await settle();
  };
  return { state, loadGuestDefaults, elements, render, answer };
};

test('clicking Retry after a failed guest-defaults read keeps the pane and its error until the answer', async () => {
  const screen = guestAccessScreen();
  const firstLoad = screen.loadGuestDefaults();
  await screen.answer(new Error(LOAD_FAILURE));
  await firstLoad;
  const failed = screen.render();
  assert.ok(failed.includes(`error: ${LOAD_FAILURE}`), 'the failed read is shown');
  assert.ok(failed.includes('guest settings'), 'the guest settings show under the failure');

  // The person clicks Retry; the reads it starts are still out.
  const retry = screen.loadGuestDefaults();
  await settle();
  const waiting = screen.render();
  assert.ok(
    waiting.includes('guest settings') && !waiting.includes('loading skeleton'),
    'clicking Retry replaced the Guest access pane with a loading skeleton before the new answer arrived'
  );
  assert.ok(
    waiting.includes(`error: ${LOAD_FAILURE}`),
    'clicking Retry cleared the error before the new answer arrived'
  );

  await screen.answer();
  await retry;
  const recovered = screen.render();
  assert.ok(!recovered.includes('error:'), 'a good answer clears the error');
  assert.ok(recovered.includes('guest settings'));
});

const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';
/** The rows whose values only the guest-defaults read brings, with what the server stores. */
const STORED_ROWS = {
  'user.panes.prefs.newGuestsCanSignIn': 'off',
  'user.guest.sections.defaultTheme': 'light-default',
  'user.panes.prefs.refreshRate': 'LIVE',
  'user.panes.prefs.mayChangeRate': 'on'
};

test('after a failed first read the guest settings show no value nobody read, and Retry brings the stored ones into the same pane', async () => {
  const screen = guestAccessScreen();
  const store = hookStore();
  const Row = inert('PaneSettingRow');
  const Pane = guestPane(store.hooks, (key) => key, {
    PaneSettingRow: Row,
    fetch: async (url) =>
      reply(
        200,
        url === '/api/system/default-guest-preferences'
          ? {
              useLocalTimezone: false,
              useUtcTimezone: false,
              use24HourFormat: true,
              sharpCorners: false,
              disableTooltips: false,
              showDatasourceLabels: true,
              showClientNicknames: false,
              allowedTimeFormats: ['server-24h']
            }
          : { enabledByDefault: false, durationHours: 2, maxThreadCount: null }
      )
  });
  /** Where the screen mounts the settings: a change of place or key would build a new pane. */
  const mountedAt = [];
  /** The control of each row the settings draw, by the row's label. */
  const drawRows = async () => {
    let rows;
    for (let step = 0; step < 6; step += 1) {
      await settle();
      const children = screen.elements().props.children;
      const index = children.findIndex((child) => child?.type === HeldPane);
      const settings = children[index].props.children;
      mountedAt.push(`${index} ${settings.key}`);
      rows = elementsIn(store.draw(() => Pane(settings.props))).filter(
        (element) => element.type === Row
      );
    }
    return Object.fromEntries(
      rows.map((row) => [
        row.props.label,
        elementsIn(row).find((element) => element.props.onChange !== undefined).props
      ])
    );
  };
  const storedRows = (rows) =>
    Object.fromEntries(
      Object.keys(STORED_ROWS)
        .filter((label) => label in rows)
        .map((label) => [label, rows[label].value])
    );

  const firstLoad = screen.loadGuestDefaults();
  await screen.answer(new Error(LOAD_FAILURE));
  await firstLoad;
  assert.ok(screen.render().includes(`error: ${LOAD_FAILURE}`));
  const failed = await drawRows();
  assert.deepEqual(storedRows(failed), {}, 'the pane shows values nobody read');
  failed[SHARP_CORNERS].onChange('on');

  const retry = screen.loadGuestDefaults();
  assert.deepEqual(storedRows(await drawRows()), {}, 'the running Retry shows values nobody read');
  await screen.answer();
  await retry;
  const recovered = await drawRows();
  assert.deepEqual(storedRows(recovered), STORED_ROWS);
  assert.equal(recovered[SHARP_CORNERS].value, 'on', 'the change made before Retry is gone');

  const laterLoad = screen.loadGuestDefaults();
  await screen.answer(new Error(LOAD_FAILURE));
  await laterLoad;
  assert.ok(screen.render().includes(`error: ${LOAD_FAILURE}`));
  assert.deepEqual(storedRows(await drawRows()), STORED_ROWS, 'a later failure took the rows away');
  assert.deepEqual([...new Set(mountedAt)], ['1 guestAccess'], 'the pane was built again');
  store.unmount();
});

const GROUPS = ['guestSignIn', 'guestPrefill', 'guestSees'].map(
  (name) => `user.panes.sections.${name}`
);

const READ = guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 });
const UNREAD = Object.assign(guestProps(null), {
  guestDefaultsLoaded: false,
  guestDefaultsError: LOAD_FAILURE
});

for (const [name, settings, paneReads, drawn] of [
  ['the guest settings and the pane read', READ, 200, GROUPS],
  ['the guest settings unread', UNREAD, 200, GROUPS.slice(1)],
  ['neither of the two read', UNREAD, 500, GROUPS.slice(1)]
])
  test(`every group heading of the Guest access pane has something under it, ${name}`, async () => {
    const store = hookStore();
    const Group = inert('PaneSection');
    const [Row, Failure] = [inert('PaneSettingRow'), inert('ErrorBlock')];
    const Pane = guestPane(store.hooks, (key) => key, {
      PaneSection: Group,
      PaneSettingRow: Row,
      ErrorBlock: Failure,
      fetch: async () => reply(paneReads, { enabledByDefault: false, durationHours: 2 })
    });
    let groups;
    for (let step = 0; step < 6; step += 1) {
      await settle();
      groups = elementsIn(store.draw(() => Pane(settings))).filter(({ type }) => type === Group);
    }
    store.unmount();
    const holds = ({ type, props }) =>
      type === Row || type === Failure || props.className?.startsWith('users-svc ');
    assert.deepEqual(
      groups
        .filter((group) => !elementsIn(group.props.children).some(holds))
        .map((group) => group.props.title),
      [],
      'a heading stands with nothing under it'
    );
    assert.deepEqual(
      groups.map((group) => group.props.title),
      drawn
    );
  });
