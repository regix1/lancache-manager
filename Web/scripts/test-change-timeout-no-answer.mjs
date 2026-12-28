import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, quietConsole, turn, turns } from './component-hooks.mjs';
import {
  elementsIn,
  inert,
  ofType,
  saveBar as readSaveBar,
  textsIn,
  withStubs
} from './component-tree.mjs';
import { createDialogHarness } from './count-dialog-harness.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { startWizard } from './log-processing-step.mjs';
import { LOST_ANSWERS, refusedChange } from './lost-answers.mjs';
import {
  PREFILL_SERVICES,
  guestSession,
  mountSessionPreferencesPane,
  rowFor,
  storedRow
} from './session-preferences-pane.mjs';
import { cancelWithoutAnswer, flush, openPage } from './status-check-cancel.mjs';
import {
  driveCancel,
  elements,
  loadCancel,
  makeBar,
  notice,
  runningCard
} from './status-word-mounts.mjs';
import { waitFor } from './tab-page.mjs';
import { compileToUrl, compileTree, make, moduleUrl } from './transpile-module.mjs';

const NO_ANSWER = 'common.errors.changeNoAnswer';
const TIMEOUT_KEY = 'errors.http.timeout';
const CANCEL_FAILED = 'common.notifications.cancelOperationFailed';
const FORCE_KILL_FAILED = 'common.notifications.forceKillOperationFailed';
const CLOSE_FAILED = 'common.notifications.closeOperationFailed';
const RETRY_REPAIR_FAILED = 'common.notifications.retryRepairFailed';

const timeoutError = LOST_ANSWERS['the answer took too long'];

const i18nUrl = moduleUrl('export default { t: (key) => key };');
const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
  '@/i18n': i18nUrl,
  '@utils/constants': moduleUrl('export const APP_EVENTS = { AUTH_STATE_CHANGED: "auth" };')
});
const errorHelpers = await import(
  await compileToUrl('../src/utils/error.ts', {
    '@/i18n': i18nUrl,
    '../services/apiError': apiErrorUrl
  })
);
const { getChangeErrorMessage, getErrorMessage, isUnansweredError } = errorHelpers;
// The harnesses below bind only what a handler imports today. A name they leave out reads the
// shipped helper from the global scope, so a handler that starts to use one runs it for real.
Object.assign(globalThis, { getChangeErrorMessage, isUnansweredError });
const { TIME_SETTING_VALUES } = await import(
  await compileTree('../src/contexts/TimezoneContext.types.ts')
);

const shippedFetch = globalThis.fetch;
const shippedWindow = globalThis.window;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
  globalThis.window = shippedWindow;
});

const failureAlertText = (alertElement) =>
  elementsIn(alertElement)
    .flatMap((node) => {
      const children = node.props?.children;
      if (typeof children === 'string') return [children];
      if (Array.isArray(children)) return children.filter((child) => typeof child === 'string');
      return [];
    })
    .join(' ');

const tWithValues = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);
const withTarget = (title, target) =>
  tWithValues('common.notifications.runNameWithTarget', { title, target });

/**
 * Whether the single popup names the control the person used on its first line and reports that no
 * answer came on its second line, without calling the change failed, timed out, or undefined.
 */
const tellsNoAnswer = (popups, failedTitle, expectedAction) => {
  const lines = popups
    .flatMap(({ message, error }) => [message, error])
    .filter((line) => line !== undefined);
  return (
    popups.length === 1 &&
    popups[0].message === expectedAction &&
    popups[0].error === NO_ANSWER &&
    ![failedTitle, TIMEOUT_KEY, 'undefined'].some((line) => lines.includes(line))
  );
};

/** The popups a `loadCancel` page was sent. */
const shownToasts = ({ toasts }) =>
  toasts.filter((event) => event.type === 'show-toast').map((event) => event.detail);

const VERDICT_CARD = 'src/components/features/management/status-check/VerdictCard.tsx';

/** What the shipped Status Check card draws for `page`: its failure texts and whether Cancel is busy. */
const drawStatusCheck = (page) => {
  const Card = make(
    VERDICT_CARD,
    'VerdictCard',
    withStubs(VERDICT_CARD, {
      ...errorHelpers,
      React,
      VERDICT_KIND_LEVEL: {},
      useTranslation: () => ({ t: (key) => key }),
      useFormattedDateTime: () => ''
    })
  );
  const tree = Card({
    lastResult: null,
    isRunning: page.isRunning,
    progress: null,
    runError: page.runErrors.at(-1) ?? null,
    ribbonSegments: [],
    ribbonInteractive: false,
    canceling: page.canceling
  });
  const cancel = ofType(tree, 'Button').find((button) => button.props.children === 'common.cancel');
  return {
    alerts: ofType(tree, 'Alert').flatMap((alert) => textsIn(alert)),
    cancelBusy: cancel?.props.loading === true
  };
};

test('run card cancel and force stop keep canceling state and report no answer on timeout', async () => {
  const problems = [];

  const cancelCase = await loadCancel('timeout-cancel');
  const cancelCards = [runningCard()];
  cancelCase.api.setCancel(() => Promise.reject(timeoutError()));
  await driveCancel(cancelCase.cancel, cancelCards, cancelCards[0]);
  const afterCancel = cancelCards[0];
  const cancelToasts = shownToasts(cancelCase);
  if (
    afterCancel.status !== 'canceling' ||
    afterCancel.details.cancelPending ||
    !cancelCase.cancel.willForceStop(afterCancel)
  ) {
    problems.push(
      `cancel timeout lost canceling state: status=${afterCancel.status}, details=${JSON.stringify(afterCancel.details)}`
    );
  }
  if (!tellsNoAnswer(cancelToasts, CANCEL_FAILED, 'common.actions.cancel')) {
    problems.push(`cancel timeout toasts=${JSON.stringify(cancelToasts)}`);
  }

  const backgroundCase = await loadCancel('timeout-background-cancel');
  const backgroundCards = [{ ...runningCard(), type: 'log_rotation' }];
  backgroundCase.api.setCancel(() => Promise.reject(timeoutError()));
  await driveCancel(backgroundCase.cancel, backgroundCards, backgroundCards[0]);
  const backgroundToasts = shownToasts(backgroundCase);
  if (
    !tellsNoAnswer(
      backgroundToasts,
      CANCEL_FAILED,
      withTarget(
        'common.notifications.cancelOperationAria',
        'management.schedules.services.logRotation.displayName'
      )
    )
  ) {
    problems.push(`background cancel timeout toasts=${JSON.stringify(backgroundToasts)}`);
  }

  const forceCase = await loadCancel('timeout-force-kill');
  const forceCards = [
    {
      ...runningCard(),
      status: 'canceling',
      details: {
        ...runningCard().details,
        cancelRequested: true,
        cancelSent: true,
        canceling: true
      }
    }
  ];
  forceCase.api.setForceKill(() => Promise.reject(timeoutError()));
  await driveCancel(forceCase.cancel, forceCards, forceCards[0]);
  const afterForce = forceCards[0];
  const forceToasts = shownToasts(forceCase);
  if (
    afterForce.status !== 'canceling' ||
    afterForce.details.cancelPending ||
    !forceCase.cancel.willForceStop(afterForce)
  ) {
    problems.push(
      `force stop timeout lost canceling state: status=${afterForce.status}, details=${JSON.stringify(afterForce.details)}`
    );
  }
  if (
    !tellsNoAnswer(
      forceToasts,
      FORCE_KILL_FAILED,
      withTarget(
        'common.notifications.forceStop',
        'management.schedules.services.gameDetection.displayName'
      )
    )
  ) {
    problems.push(`force stop timeout toasts=${JSON.stringify(forceToasts)}`);
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});

// test-status-check-unanswered-cancel.mjs checks that the next press then sends the cancel again.
test('status check cancel goes idle and reports no answer on timeout', async () => {
  const { page } = await cancelWithoutAnswer();

  const afterTimeout = drawStatusCheck(page);
  assert.equal(afterTimeout.cancelBusy, false, 'Cancel stayed busy after a timed-out request');
  assert.deepEqual(afterTimeout.alerts, [NO_ANSWER]);
});

test('an answered status check cancel stays busy, and a second press sends nothing', async () => {
  const { page, replies, handlers, handleCancel } = openPage();
  void handleCancel();
  await flush();
  replies[0].resolve({});
  await flush();

  const afterAnswer = drawStatusCheck(page);
  void handleCancel();
  await flush();

  const problems = [];
  if (!afterAnswer.cancelBusy) {
    problems.push('Cancel became idle although the server took the cancel');
  }
  if (page.cancels.length !== 1) {
    problems.push(`second Cancel click sent ${page.cancels.length} requests`);
  }

  handlers.get('StatusCheckComplete')({
    operationId: 'run-a',
    success: false,
    canceled: true,
    stageKey: 'signalr.statusCheck.canceled'
  });
  await flush();
  if (page.canceling) {
    problems.push('Cancel stayed busy after the sweep ended');
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});

test('setup log step force stop does not read as failed and shows the pass ending after timeout', async () => {
  const wizard = await startWizard({
    forceKillError: timeoutError(),
    endingOnForceStop: 'canceled'
  });
  try {
    const beforeClick = wizard.view().texts;
    await wizard.forceStop();
    const afterClick = wizard.view();
    const problems = [];
    // The step may say that no answer came, or say nothing: the pass ending follows either way.
    const added = afterClick.texts.filter(
      (text) => !beforeClick.includes(text) && text !== NO_ANSWER
    );
    if (added.length > 0) {
      problems.push(`unexpected notice after force stop timeout: ${JSON.stringify(added)}`);
    }
    if (!afterClick.spinner) {
      problems.push('spinner stopped before the pass ending was read');
    }

    await wizard.advanceTo(10);
    const afterPoll = wizard.view();
    if (
      afterPoll.spinner ||
      afterPoll.texts.includes(NO_ANSWER) ||
      !afterPoll.texts.includes('initialization.logProcessing.canceled')
    ) {
      problems.push(
        `watchdog did not read the canceled ending within 10s: spinner=${afterPoll.spinner}, texts=${JSON.stringify(afterPoll.texts)}`
      );
    }
    assert.deepEqual(problems, [], problems.join('\n'));
  } finally {
    wizard.dispose();
  }
});

test('closing a kept card and retrying a repair report no answer instead of failed on timeout', async () => {
  const problems = [];

  // The shipped popup writer runs, and `toasts` holds each event it sends to the window.
  const closeCase = await loadCancel('timeout-close');
  const kept = {
    ...notice('card-1'),
    type: 'eviction_scan',
    status: 'failed',
    details: { operationId: 'op-1', closeOperationIds: ['op-1'] }
  };
  const removed = [];
  const closeBar = makeBar(
    [kept],
    {},
    {},
    {
      remove: (...args) => removed.push(args),
      closeOperation: () => Promise.reject(timeoutError()),
      getErrorMessage,
      notifyToastError: closeCase.cancel.notifyToastError
    }
  );
  try {
    closeBar.render();
    const item = elements(closeBar.tree).find(
      (node) => node.type === 'UnifiedNotificationItem' && node.props.notification.id === kept.id
    );
    closeBar.event(() => item.props.onDismiss(kept.id));
    await turns(6);
    closeBar.advance(1000);
    if (removed.length !== 0) {
      problems.push(`kept card was removed after timeout: ${JSON.stringify(removed)}`);
    }
    const closeToasts = shownToasts(closeCase);
    if (
      !tellsNoAnswer(
        closeToasts,
        CLOSE_FAILED,
        withTarget(
          'common.dismiss',
          'management.schedules.services.cacheReconciliation.displayName'
        )
      )
    ) {
      problems.push(`close timeout toasts=${JSON.stringify(closeToasts)}`);
    }
  } finally {
    closeBar.dispose();
  }

  const untitledCloseCase = await loadCancel('timeout-close-untitled');
  const untitledKept = {
    ...notice('card-generic'),
    type: 'generic',
    status: 'failed',
    details: { operationId: 'op-generic', closeOperationIds: ['op-generic'] }
  };
  const untitledCloseBar = makeBar(
    [untitledKept],
    {},
    {},
    {
      remove: () => undefined,
      closeOperation: () => Promise.reject(timeoutError()),
      getErrorMessage,
      notifyToastError: untitledCloseCase.cancel.notifyToastError
    }
  );
  try {
    untitledCloseBar.render();
    const item = elements(untitledCloseBar.tree).find(
      (node) =>
        node.type === 'UnifiedNotificationItem' && node.props.notification.id === untitledKept.id
    );
    untitledCloseBar.event(() => item.props.onDismiss(untitledKept.id));
    await turns(6);
    untitledCloseBar.advance(1000);
    const untitledCloseToasts = shownToasts(untitledCloseCase);
    if (!tellsNoAnswer(untitledCloseToasts, CLOSE_FAILED, 'common.dismiss')) {
      problems.push(`untitled close timeout toasts=${JSON.stringify(untitledCloseToasts)}`);
    }
  } finally {
    untitledCloseBar.dispose();
  }

  const retryCase = await loadCancel('timeout-retry-repair');
  const failedRepair = {
    ...notice('repair-1'),
    type: 'cache_repair',
    status: 'failed',
    details: { operationId: 'op-2', repairFailed: true, closeOperationIds: ['op-2'] }
  };
  const retryBar = makeBar(
    [failedRepair],
    {},
    {},
    {
      retryRepair: () => Promise.reject(timeoutError()),
      getErrorMessage,
      notifyToastError: retryCase.cancel.notifyToastError
    }
  );
  try {
    retryBar.render();
    const item = elements(retryBar.tree).find(
      (node) =>
        node.type === 'UnifiedNotificationItem' && node.props.notification.id === failedRepair.id
    );
    await item.props.onRetryRepair(failedRepair);
    const retryToasts = shownToasts(retryCase);
    if (
      !tellsNoAnswer(
        retryToasts,
        RETRY_REPAIR_FAILED,
        withTarget('common.retry', 'common.notifications.titles.cacheRepair')
      )
    ) {
      problems.push(`retry repair timeout toasts=${JSON.stringify(retryToasts)}`);
    }
  } finally {
    retryBar.dispose();
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});

test('session preferences do not call a save without an answer failed, and its text leaves once stored', async () => {
  const problems = [];
  const cases = [
    {
      name: 'refreshRate',
      edit: (pane, controls) => {
        const dropdown = controls.dropdownFor('user.panes.prefs.refreshRate');
        dropdown.props.onChange('ULTRA');
      },
      push: async (pane, server, hub) => {
        server.stored = { ...server.stored, refreshRate: 'ULTRA' };
        hub.deliver('GuestRefreshRateUpdated', { sessionId: 'guest-1', refreshRate: 'ULTRA' });
        await pane.settle();
      }
    },
    {
      name: 'sharpCorners',
      edit: (pane, controls) => {
        const toggle = controls.toggleFor('user.guest.preferences.sharpCorners.label');
        toggle.props.onChange('on');
      },
      push: async (pane, server, hub) => {
        server.stored = { ...server.stored, sharpCorners: true };
        hub.deliver('UserPreferencesUpdated', {
          sessionId: 'guest-1',
          preferences: { ...server.stored }
        });
        await pane.settle();
      }
    },
    {
      name: 'steamPrefillAccess',
      edit: (pane, controls) => {
        const toggle = controls.prefillToggleFor('Steam');
        toggle.props.onChange('on');
      },
      push: async (pane, _server, _hub, session) => {
        pane.view({ ...session, steamPrefillEnabled: true, steamPrefillExpiresAt: null });
        await pane.settle();
      }
    }
  ];

  for (const item of cases) {
    const session = guestSession(
      Object.fromEntries(PREFILL_SERVICES.map((service) => [service.sessionExpiresAtField, null]))
    );
    const server = { stored: storedRow({ refreshRate: 'STANDARD', sharpCorners: false }) };
    const api = {
      getFetchOptions: () => ({}),
      getSessionPreferences: async () => ({ ...server.stored }),
      setSessionRefreshRate: () => Promise.reject(timeoutError()),
      updateSessionPreference: () => Promise.reject(timeoutError()),
      toggleGuestPrefillService: () => Promise.reject(timeoutError())
    };
    const pane = await mountSessionPreferencesPane({
      session,
      viewer: 'admin',
      api,
      getErrorMessage
    });
    await pane.settle();

    const controls = {
      dropdownFor: (label) => {
        const row = rowFor(pane.PaneSettingRow, pane.view(), label);
        assert.ok(row, `${item.name}: missing row ${label}`);
        return elementsIn(row).find((element) => element.type === pane.EnhancedDropdown);
      },
      toggleFor: (label) => {
        const row = rowFor(pane.PaneSettingRow, pane.view(), label);
        assert.ok(row, `${item.name}: missing row ${label}`);
        return elementsIn(row).find((element) => element.type === pane.ToggleSwitch);
      },
      prefillToggleFor: (displayName) => {
        const row = elementsIn(pane.view()).find(
          (element) =>
            element.props?.className === 'users-svc users-svc--one' &&
            elementsIn(element).some((child) => child.props?.children === displayName)
        );
        assert.ok(row, `${item.name}: missing prefill row ${displayName}`);
        return elementsIn(row).find((element) => element.type === pane.ToggleSwitch);
      }
    };

    item.edit(pane, controls);
    await pane.settle();
    const saveBar = readSaveBar(pane.SaveBar, pane.view());
    assert.ok(saveBar, `${item.name}: missing SaveBar`);
    saveBar.onSave();
    await pane.settle();

    const failedBar = readSaveBar(pane.SaveBar, pane.view());
    const failure = failedBar?.failure ?? null;
    const text = failure ? failureAlertText(failure) : null;
    if (failure?.props.title !== undefined || text !== NO_ANSWER) {
      problems.push(
        `${item.name}: expected no title and text=${NO_ANSWER}, got title=${JSON.stringify(failure?.props.title)} text=${JSON.stringify(text)}`
      );
    }

    await item.push(pane, server, pane.hub, session);
    const settledBar = readSaveBar(pane.SaveBar, pane.view());
    if (settledBar?.failure !== null) {
      problems.push(`${item.name}: failure alert stayed visible after the stored value arrived`);
    }
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});

test('guest access settings name a refused setting, do not call one without an answer failed, and its text leaves once stored', async () => {
  const ToggleSwitch = inert('ToggleSwitch');
  const EnhancedDropdown = inert('EnhancedDropdown');
  const MultiSelectDropdown = inert('MultiSelectDropdown');
  const PaneSettingRow = inert('PaneSettingRow');
  const SaveBar = inert('SaveBar');
  const Button = inert('Button');
  const Alert = inert('Alert');

  const mountGuest = async (fetchHandler, hostOverrides = {}) => {
    const store = hookStore();
    const hub = eventHub();
    globalThis.fetch = fetchHandler;
    const props = {
      ...guestProps({ durationHours: 6, source: 'ui', envVarValue: 6 }),
      availableThemes: [
        { id: 'dark-default', name: 'Dark' },
        { id: 'light-default', name: 'Light' }
      ],
      ...hostOverrides
    };
    const Pane = guestPane(store.hooks, (key) => key, {
      useSignalR: () => ({ on: hub.on, off: hub.off, isConnected: true }),
      ToggleSwitch,
      EnhancedDropdown,
      MultiSelectDropdown,
      PaneSettingRow,
      SaveBar,
      Button,
      Alert
    });
    const draw = () => {
      const tree = store.draw(() => Pane(props));
      const row = (label) => rowFor(PaneSettingRow, tree, label);
      const saveBar = readSaveBar(SaveBar, tree);
      const failure =
        React.isValidElement(saveBar?.failure) && saveBar.failure.type === Alert
          ? saveBar.failure
          : null;
      const serviceRow = (displayName) =>
        elementsIn(tree).find(
          (element) =>
            element.props?.className === 'users-svc users-svc--two' &&
            elementsIn(element).some((child) => child.props?.children === displayName)
        );
      return {
        tree,
        row,
        serviceRow,
        save: saveBar,
        failure: failure ? { title: failure.props.title, text: failureAlertText(failure) } : null
      };
    };
    // Draws after each turn, so a change an effect makes on one draw is on screen at the next.
    const settle = async () => {
      for (let step = 0; step < 12; step += 1) {
        draw();
        await turn();
      }
      return draw();
    };
    await settle();
    return { draw, settle, props, hub, unmount: store.unmount };
  };

  const defaultPrefsResponse = {
    useLocalTimezone: false,
    useUtcTimezone: false,
    use24HourFormat: true,
    sharpCorners: false,
    disableTooltips: false,
    showDatasourceLabels: true,
    showClientNicknames: false,
    allowedTimeFormats: [...TIME_SETTING_VALUES]
  };
  const prefillPaths = new Set(PREFILL_SERVICES.map((service) => service.guestConfigPath));
  const okJson = (body) => ({ ok: true, status: 200, json: async () => body });

  const baseFetch = (url, options, timeoutMatch) => {
    const address = String(url);
    const method = options?.method ?? 'GET';
    if (timeoutMatch && timeoutMatch(address, method)) {
      return Promise.reject(saveError());
    }
    if (method === 'GET' && address === '/api/system/default-guest-preferences') {
      return Promise.resolve(okJson(defaultPrefsResponse));
    }
    if (method === 'GET' && prefillPaths.has(address)) {
      return Promise.resolve(
        okJson({ enabledByDefault: false, durationHours: 2, maxThreadCount: null })
      );
    }
    return Promise.resolve(okJson({}));
  };

  const problems = [];
  // How the save under test ends; each setting is saved once with either ending.
  let saveError;
  const checkSetting = async (name, refusedTitle, { hostOverrides, fetchMatch, edit, push }) => {
    for (const [ending, expected] of [
      [refusedChange, { title: refusedTitle, text: 'Refused' }],
      [timeoutError, { title: undefined, text: NO_ANSWER }]
    ]) {
      saveError = ending;
      const mounted = await mountGuest(
        (url, options) => baseFetch(url, options, fetchMatch),
        hostOverrides
      );
      try {
        edit(mounted.draw());
        const edited = await mounted.settle();
        edited.save.onSave();
        const { failure: failed } = await mounted.settle();
        if (failed?.title !== expected.title || failed?.text !== expected.text) {
          problems.push(
            `${name}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(failed)}`
          );
        }
        if (ending === refusedChange) continue;
        push(mounted);
        if ((await mounted.settle()).failure !== null) {
          problems.push(`${name}: failure alert stayed visible after the stored value arrived`);
        }
      } finally {
        mounted.unmount();
      }
    }
  };

  await checkSetting('guestModeLocked', 'user.errors.updateGuestLock', {
    hostOverrides: { onToggleGuestLock: () => Promise.reject(saveError()) },
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.newGuestsCanSignIn'))
        .find((node) => node.type === ToggleSwitch)
        .props.onChange('off'),
    push: (mounted) => {
      mounted.props.guestModeLocked = true;
    }
  });
  await checkSetting('durationHours', 'user.errors.updateGuestDuration', {
    hostOverrides: { onDurationChange: () => Promise.reject(saveError()) },
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.sessionLength'))
        .find((node) => node.type === EnhancedDropdown)
        .props.onChange('12'),
    push: (mounted) => {
      mounted.props.guestDuration = { durationHours: 12, source: 'ui', envVarValue: 6 };
    }
  });
  await checkSetting('theme', 'user.errors.updateGuestTheme', {
    hostOverrides: { onGuestThemeChange: () => Promise.reject(saveError()) },
    edit: (view) =>
      elementsIn(view.row('user.guest.sections.defaultTheme'))
        .find((node) => node.type === EnhancedDropdown)
        .props.onChange('light-default'),
    push: (mounted) => {
      mounted.props.defaultGuestTheme = 'light-default';
    }
  });
  await checkSetting('refreshRate', 'user.errors.updateGuestRefreshRate', {
    hostOverrides: { onGuestRefreshRateChange: () => Promise.reject(saveError()) },
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.refreshRate'))
        .find((node) => node.type === EnhancedDropdown)
        .props.onChange('ULTRA'),
    push: (mounted) => {
      mounted.props.defaultGuestRefreshRate = 'ULTRA';
    }
  });
  await checkSetting('refreshRateLocked', 'user.errors.updateGuestRefreshRateLock', {
    hostOverrides: { onGuestRefreshRateLockChange: () => Promise.reject(saveError()) },
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.mayChangeRate'))
        .find((node) => node.type === ToggleSwitch)
        .props.onChange('off'),
    push: (mounted) => {
      mounted.props.guestRefreshRateLocked = true;
    }
  });

  for (const toggleCase of [
    {
      key: 'sharpCorners',
      label: 'user.guest.preferences.sharpCorners.label',
      next: 'on',
      pushed: true
    },
    {
      key: 'disableTooltips',
      label: 'activeSessions.preferencesModal.tooltips',
      next: 'off',
      pushed: true
    },
    {
      key: 'showDatasourceLabels',
      label: 'user.guest.preferences.datasourceLabels.label',
      next: 'off',
      pushed: false
    },
    {
      key: 'showClientNicknames',
      label: 'user.guest.preferences.clientNicknames.label',
      next: 'on',
      pushed: true
    }
  ]) {
    await checkSetting(toggleCase.key, 'user.guest.errors.updateDefault', {
      fetchMatch: (address, method) =>
        method === 'PATCH' && address === `/api/system/default-guest-preferences/${toggleCase.key}`,
      edit: (view) =>
        elementsIn(view.row(toggleCase.label))
          .find((node) => node.type === ToggleSwitch)
          .props.onChange(toggleCase.next),
      push: (mounted) =>
        mounted.hub.deliver('DefaultGuestPreferencesChanged', {
          key: toggleCase.key,
          value: toggleCase.pushed
        })
    });
  }

  await checkSetting('allowedTimeFormats', 'user.guest.errors.updateAllowedTimeFormats', {
    fetchMatch: (address, method) =>
      method === 'PATCH' &&
      address === '/api/system/default-guest-preferences/allowed-time-formats',
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.timeFormats'))
        .find((node) => node.type === MultiSelectDropdown)
        .props.onChange(['server-24h', 'local-24h']),
    push: (mounted) =>
      mounted.hub.deliver('AllowedTimeFormatsChanged', {
        formats: ['server-24h', 'local-24h']
      })
  });

  await checkSetting('defaultClockFallback', 'user.guest.errors.updateDefaultTimeFormat', {
    fetchMatch: (address, method) =>
      method === 'PATCH' && address === '/api/system/default-guest-preferences/clock',
    edit: (view) =>
      elementsIn(view.row('user.panes.prefs.timeFormats'))
        .find((node) => node.type === MultiSelectDropdown)
        .props.onChange(['local-24h']),
    push: (mounted) =>
      mounted.hub.deliver('DefaultGuestPreferencesChanged', {
        key: 'clock',
        clock: { useLocalTimezone: true, useUtcTimezone: false, use24HourFormat: true }
      })
  });

  for (const service of PREFILL_SERVICES) {
    await checkSetting(`prefill:${service.id}`, 'user.guest.prefill.errors.update', {
      fetchMatch: (address, method) => method === 'POST' && address === service.guestConfigPath,
      edit: (view) =>
        elementsIn(view.serviceRow(service.displayName))
          .find((node) => node.type === ToggleSwitch)
          .props.onChange('on'),
      push: (mounted) =>
        mounted.hub.deliver(service.guestConfigChangedEvent, {
          enabledByDefault: true,
          durationHours: 2,
          ...(service.supportsMaxThreads ? { [service.configEventThreadField]: null } : {})
        })
    });
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});

test('stopping a file count reports no answer instead of failed after repeated timeouts', async () => {
  const problems = [];
  for (const dialog of ['game', 'service']) {
    const popups = [];
    const { notifyError } = make('src/hooks/useErrorHandler.ts', 'useErrorHandler', {
      ...errorHelpers,
      useCallback: (callback) => callback,
      useNotifications: () => ({ addNotification: (popup) => popups.push(popup) })
    })();
    const api = {
      startNamedGameCacheFileCount: () =>
        Promise.resolve({ operationId: 'count-1', status: 'running' }),
      startServiceCacheFileCount: () =>
        Promise.resolve({ operationId: 'count-1', status: 'running' }),
      getCacheFileCountStatus: (operationId) =>
        Promise.resolve({
          operationId,
          isProcessing: true,
          stageKey:
            dialog === 'service'
              ? 'signalr.serviceRemove.cache.sweeping'
              : 'signalr.gameRemove.cache.sweeping'
        }),
      stopCacheFileCount: () => Promise.reject(timeoutError())
    };
    const harness = createDialogHarness(api, { dialog, cancelRetryMs: 5, notifyError });
    await quietConsole(async () => {
      const cleanup = harness.open();
      await turns(4);
      cleanup();
      await waitFor(() => popups.length > 0, `${dialog} dialog never reported the stop timeout`);
    });
    if (!tellsNoAnswer(popups, CANCEL_FAILED, 'common.notifications.cancelCacheFileCount')) {
      const lines = popups.map(({ message, error }) => ({ message, error }));
      problems.push(`${dialog} dialog: popups=${JSON.stringify(lines)}`);
    }
  }
  assert.deepEqual(problems, [], problems.join('\n'));
});

test('keeping a file count in the background shows no answer on timeout', async () => {
  const problems = [];
  for (const dialog of ['game', 'service']) {
    const api = {
      startNamedGameCacheFileCount: () =>
        Promise.resolve({ operationId: 'count-1', status: 'running' }),
      startServiceCacheFileCount: () =>
        Promise.resolve({ operationId: 'count-1', status: 'running' }),
      getCacheFileCountStatus: (operationId) =>
        Promise.resolve({
          operationId,
          isProcessing: true,
          stageKey:
            dialog === 'service'
              ? 'signalr.serviceRemove.cache.sweeping'
              : 'signalr.gameRemove.cache.sweeping'
        }),
      keepCacheFileCountInBackground: () => Promise.reject(timeoutError()),
      stopCacheFileCount: () => Promise.resolve()
    };
    const harness = createDialogHarness(api, { dialog });
    const cleanup = harness.open();
    try {
      await turn();
      await turn();
      await harness.clickBackground();
      await turns(4);
      const shown = harness.state.removalError.value?.text ?? null;
      if (shown !== NO_ANSWER) {
        problems.push(`${dialog} dialog: expected ${NO_ANSWER}, got ${JSON.stringify(shown)}`);
      }
    } finally {
      cleanup();
    }
  }
  assert.deepEqual(problems, [], problems.join('\n'));
});
