import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { sameStoredValue } from '../src/components/features/user/preferenceDraftUtils.ts';
import ts from 'typescript';
import { hookStore, stubTimeout } from './component-hooks.mjs';
import { newestReadOn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  changeFailure,
  failedAttempt,
  failedWith,
  isUnansweredError,
  shownTexts
} from './failure-attempt.mjs';
import {
  component,
  containerListWait,
  containerSignalRSource,
  containerSource,
  flush,
  h,
  hooks,
  mountContainers,
  NO_LOGIN_STORE,
  order,
  refreshThrottleSource,
  steamContainer
} from './scheduled-containers.mjs';
import { runCard } from './prefill-panel.mjs';
import { runningRun } from './prefill-page.mjs';
import {
  appTranslator,
  bindLifted,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  loadApi,
  parseSource
} from './transpile-module.mjs';

const { shownGameName } = await import(await compileToUrl('../src/utils/shownGameName.ts'));

const detailSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx',
  ts.ScriptKind.TSX
);
const panelSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPlatformsPanel.tsx',
  ts.ScriptKind.TSX
);
const platformSectionSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPlatformSection.tsx',
  ts.ScriptKind.TSX
);
const configModalSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillConfigModal.tsx',
  ts.ScriptKind.TSX
);
const gameSelectionSource = parseSource(
  'src/components/features/prefill/GameSelectionModal.tsx',
  ts.ScriptKind.TSX
);
const persistentCardSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPersistentCard.tsx',
  ts.ScriptKind.TSX
);
const progressCardSource = parseSource(
  'src/components/features/prefill/PrefillProgressCard.tsx',
  ts.ScriptKind.TSX
);
const actionMenuSource = parseSource('src/components/ui/ActionMenu.tsx', ts.ScriptKind.TSX);
const modalSource = parseSource('src/components/ui/Modal.tsx', ts.ScriptKind.TSX);
const exitPresenceSource = parseSource('src/hooks/useExitPresence.ts', ts.ScriptKind.TS);
const heldValueSource = parseSource('src/hooks/useHeldValue.ts', ts.ScriptKind.TS);
// Modal imports its close duration; the harness binds the value the hook file declares.
const MODAL_EXIT_MS = Number(
  /export const MODAL_EXIT_MS = (\d+);/.exec(
    readFileSync(new URL('../src/hooks/useExitPresence.ts', import.meta.url), 'utf8')
  )[1]
);
const schedulesCss = readFileSync(
  new URL('../src/components/features/management/schedules/SchedulesSection.css', import.meta.url),
  'utf8'
);

test('phone download actions stack at one shared full width instead of wrapping their labels', () => {
  assert.match(
    schedulesCss,
    /@media \(max-width: 639px\)[\s\S]*?\.scheduled-prefill-record-games\s*{[\s\S]*?grid-template-columns: minmax\(0, 1fr\);[\s\S]*?gap: 0\.5rem;[\s\S]*?width: 100%;/
  );
  assert.match(
    schedulesCss,
    /@media \(min-width: 640px\)\s*{\s*\.scheduled-prefill-record-games button\s*{\s*width: 12rem;/
  );
});

test('a failed schedules load shows the shared error block once, not inside a second red panel', () => {
  const section = readFileSync(
    new URL(
      '../src/components/features/management/schedules/SchedulesSection.tsx',
      import.meta.url
    ),
    'utf8'
  );
  // The error block draws its own red alert; a colored wrapper around it doubled the red.
  assert.match(
    section,
    /if \(error && schedules\.length === 0\) \{\s*return \(\s*<TabPanel tabId="schedules">\s*<ErrorBlock\s*title=\{t\('management\.schedules\.fetchError'\)\}/
  );
  assert.doesNotMatch(schedulesCss, /\.schedules-error\b/);
});
const prefillCss = readFileSync(
  new URL('../src/styles/features/prefill.css', import.meta.url),
  'utf8'
);
const en = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url), 'utf8')
);
const zh = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/zh.json', import.meta.url), 'utf8')
);
const focusUrl = await compileToUrl('../src/utils/focus.ts');
const { getFocusable } = await import(focusUrl);
const cachedAppsUrl = await compileToUrl('../src/components/features/prefill/cachedApps.ts');
const { resolveCacheStatus } = await import(cachedAppsUrl);
const cacheStatusUrl = await compileToUrl('../src/components/features/prefill/cacheStatus.ts');
const { completeCacheApps, groupCacheApps, markCacheAppsUnknown } = await import(cacheStatusUrl);
globalThis.HTMLInputElement = class HTMLInputElement {};

test('Run Now clears only its early state when no follow-up is waiting', async () => {
  const file = process.env.SCHEDULE_ACTION_SOURCE
    ? ts.createSourceFile(
        'SchedulesSection.tsx',
        readFileSync(process.env.SCHEDULE_ACTION_SOURCE, 'utf8'),
        ts.ScriptTarget.Latest,
        true,
        ts.ScriptKind.TSX
      )
    : parseSource(
        'src/components/features/management/schedules/SchedulesSection.tsx',
        ts.ScriptKind.TSX
      );
  const declaration = findSoleNode(
    file,
    'handleRunNow callback',
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(file) === 'handleRunNow' &&
      node.initializer.getText(file).includes('ApiService.triggerSchedule')
  );
  for (const followUpWaiting of [false, true, undefined]) {
    const notifications = [];
    const pending = new Set();
    let completed = { other: 'completed' };
    const run = bindLifted(declaration.initializer.arguments[0].getText(file), {
      markStarting: (key) => pending.add(key),
      clearPending: (key) => pending.delete(key),
      setCompletedKeys: (update) => {
        completed = update(completed);
      },
      setTimeout: () => undefined,
      ApiService: {
        triggerSchedule: async () => ({
          status: 'alreadyRunning',
          followUpWaiting
        })
      },
      addNotification: (notification) => notifications.push(notification),
      getErrorMessage: (error) => error.message
    });
    await run('scheduledPrefill');
    assert.equal(pending.has('scheduledPrefill'), followUpWaiting !== false);
    assert.equal(completed.other, 'completed');
    assert.equal(completed.scheduledPrefill, followUpWaiting === false ? undefined : 'navigate');
    assert.deepEqual(notifications, []);
  }
});

test('the prefill Run Now explains itself only when no schedule is enabled', () => {
  const tooltip = findSoleNode(
    detailSource,
    'Run Now tooltip',
    (node) =>
      ts.isJsxOpeningElement(node) &&
      node.tagName.getText(detailSource) === 'Tooltip' &&
      node.attributes.getText(detailSource).includes('scheduled-prefill-card-summary__run-help')
  );
  const attribute = (element, name) =>
    element.attributes.properties
      .find((property) => property.name.getText(detailSource) === name)
      .initializer.expression.getText(detailSource);
  // A non-admin or an active run also disables the button, and "enable a schedule" would be
  // wrong then, so neither the text nor the focus stop may key on the disabled flag.
  const focusStop = tooltip.parent.children.find(ts.isJsxElement).openingElement;
  for (const text of [attribute(tooltip, 'content'), attribute(focusStop, 'tabIndex')]) {
    assert.match(text, /^noScheduleEnabled\s*\?/);
  }
  const declaration = findSoleNode(
    detailSource,
    'noScheduleEnabled',
    (node) =>
      ts.isVariableDeclaration(node) && node.name.getText(detailSource) === 'noScheduleEnabled'
  );
  const noScheduleEnabled = (loading, rows) =>
    bindLifted(`() => (${declaration.initializer.getText(detailSource)})`, { loading, rows })();
  assert.equal(noScheduleEnabled(false, [{ enabled: false }, { enabled: false }]), true);
  assert.equal(noScheduleEnabled(false, [{ enabled: false }, { enabled: true }]), false);
  assert.equal(noScheduleEnabled(true, [{ enabled: false }]), false);
  for (const locale of [en, zh]) {
    assert.equal(
      typeof locale.management.schedules.services.scheduledPrefill.runNowNoSchedule,
      'string'
    );
  }
});

const runNowSource = liftHookCallback(
  'src/components/features/management/schedules/SchedulesSection.tsx',
  'useCallback',
  'ApiService.triggerSchedule'
);

/** Runs Run Now once against one server answer, or a rejected request when `answer` is null. */
const runNowOnce = async (key, answer) => {
  const notifications = [];
  const pending = new Set();
  const run = bindLifted(runNowSource, {
    markStarting: (pendingKey) => pending.add(pendingKey),
    clearPending: (pendingKey) => pending.delete(pendingKey),
    setCompletedKeys: () => undefined,
    setTimeout: () => undefined,
    ApiService: {
      triggerSchedule: async () => {
        if (answer === null) throw new Error('Request failed with status 409');
        return answer;
      }
    },
    addNotification: (notice) => notifications.push(notice),
    getErrorMessage: (error) => error.message,
    isUnansweredError: () => false,
    t: (key, options) => (options ? `${key}(${options.service})` : key)
  });
  await run(key);
  return { notifications, pending };
};

test('a Run Now draws no popup of its own for any answer the server accepts', async () => {
  for (const [key, answer, stillPending] of [
    ['cacheReconciliation', { status: 'started' }, true],
    ['gameDetection', { status: 'alreadyRunning', followUpWaiting: false }, false],
    ['depotMapping', { status: 'alreadyRunning', followUpWaiting: true }, true],
    ['scheduledPrefill', { status: 'alreadyRunning', followUpWaiting: true }, true],
    [
      'cacheReconciliation',
      { status: 'skipped', skippedReason: 'management.schedules.waitingUntilCacheFree' },
      false
    ],
    ['gameDetection', { status: 'skipped', skippedReason: 'management.schedules.other' }, false]
  ]) {
    const { notifications, pending } = await runNowOnce(key, answer);
    assert.deepEqual(notifications, [], `${key} ${answer.status}`);
    assert.equal(pending.has(key), stillPending, `${key} ${answer.status}`);
  }
});

test('a Run Now the server refuses still shows its error popup', async () => {
  const { notifications, pending } = await runNowOnce('scheduledPrefill', null);
  assert.equal(notifications.length, 1);
  assert.equal(notifications[0].status, 'failed');
  assert.equal(
    notifications[0].message,
    'management.schedules.runNowFailed(management.schedules.services.scheduledPrefill.displayName)'
  );
  assert.equal(notifications[0].error, 'Request failed with status 409');
  assert.deepEqual(notifications[0].details, {
    notificationType: 'error',
    serviceKey: 'scheduledPrefill'
  });
  assert.equal(pending.has('scheduledPrefill'), false);
});

test('a platform Run draws no popup when it starts or is already running', async () => {
  const source = liftHookCallback(
    'src/components/features/management/schedules/SchedulesSection.tsx',
    'useCallback',
    'runScheduledPrefillService'
  );
  for (const answer of [{ alreadyRunning: false }, { alreadyRunning: true }, null]) {
    const notifications = [];
    const pending = new Set();
    const run = bindLifted(source, {
      markStarting: (key) => pending.add(key),
      clearPending: (key) => pending.delete(key),
      ApiService: {
        runScheduledPrefillService: async () => {
          if (answer === null) throw new Error('Log in first');
          return answer;
        }
      },
      addNotification: (notice) => notifications.push(notice),
      notifyError: (message, error) => notifications.push([message, error.message]),
      isUnansweredError: () => false,
      t: (key, options) => (options ? `${key}(${options.service})` : key),
      SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY: { Steam: 'steam' }
    });
    await run('Steam', 'schedule-7');
    if (answer === null) {
      assert.deepEqual(notifications, [
        [
          'management.schedules.runNowFailed(management.schedules.services.scheduledPrefill.config.services.steam)',
          'Log in first'
        ]
      ]);
      assert.equal(pending.has('Steam:schedule-7'), false);
    } else {
      assert.deepEqual(notifications, [], JSON.stringify(answer));
      assert.equal(pending.has('Steam:schedule-7'), true);
    }
  }
});

test('Run All tells the person how many services were already running', async () => {
  const source = liftHookCallback(
    'src/components/features/management/schedules/SchedulesSection.tsx',
    'useCallback',
    'ApiService.runAllSchedules()'
  );
  for (const alreadyRunningCount of [0, 2, undefined]) {
    const notifications = [];
    const steps = [];
    const run = bindLifted(source, {
      setRunningAll: (value) => steps.push(['busy', value]),
      setRunAllConfirmOpen: (value) => steps.push(['confirm', value]),
      ApiService: {
        runAllSchedules: async () => ({ triggeredCount: 3, alreadyRunningCount })
      },
      fetchSchedules: async () => steps.push(['refresh']),
      flashAll: () => steps.push(['flash']),
      addNotification: (notification) => notifications.push(notification),
      t: (key, values) => `${key}:${values.count}`,
      getErrorMessage: (error) => error.message
    });
    await run();
    assert.deepEqual(steps, [
      ['busy', true],
      ['refresh'],
      ['flash'],
      // The dialog closes on success only, so a failure can show its reason inside it.
      ['confirm', false],
      ['busy', false]
    ]);
    assert.equal(notifications.length, alreadyRunningCount ? 1 : 0);
    if (notifications.length)
      assert.equal(
        notifications[0].message,
        `management.schedules.runAllAlreadyRunning:${alreadyRunningCount}`
      );
  }
});

const anchoredSource = parseSource('src/hooks/useAnchoredPanel.ts');
const { clampToViewport, MENU_GUTTER_PX } = await import(
  await compileToUrl('../src/utils/viewportClamp.ts')
);
const widthImport = actionMenuSource.statements.find(
  (node) => ts.isImportDeclaration(node) && node.moduleSpecifier.text === '@utils/dropdownWidth'
);
const widthModule = widthImport
  ? await import(await compileToUrl('../src/utils/dropdownWidth.ts'))
  : {};

function placement(options = {}, browser = {}) {
  const window = {
    innerWidth: 390,
    innerHeight: 844,
    scrollX: 0,
    scrollY: 0,
    getComputedStyle: () => ({ fontSize: '16px' }),
    ...browser
  };
  const document = {
    documentElement: { clientWidth: window.innerWidth, clientHeight: window.innerHeight }
  };
  globalThis.window = window;
  globalThis.document = document;
  const bindings = { window, document, clampToViewport };
  for (const name of ['DEFAULT_ANCHOR_GAP_PX', 'POSITION_EPSILON_PX']) {
    const declaration = findSoleNode(
      anchoredSource,
      name,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(anchoredSource) === name
    );
    bindings[name] = bindLifted(`() => (${declaration.initializer.getText(anchoredSource)})`, {})();
  }
  for (const name of ['isSamePlacement', 'placeBelowAnchor']) {
    const declaration = getComponent(anchoredSource, name);
    bindings[name] = bindLifted(declaration.getText(anchoredSource), bindings);
  }
  const panelRef = { current: null };
  const published = [];
  let move;
  let stateIndex = 0;
  const panelStore = hookStore({ effects: false });
  const hook = bindLifted(
    getComponent(anchoredSource, 'useAnchoredPanel')
      .getText(anchoredSource)
      .replace(/^export /, ''),
    {
      ...bindings,
      ...panelStore.hooks,
      useState: (initial) => {
        const index = stateIndex++;
        const [value, setValue] = panelStore.hooks.useState(initial);
        return [
          value,
          (update) => {
            setValue((current) => {
              const next = typeof update === 'function' ? update(current) : update;
              if (index === 0) published.push(next);
              return next;
            });
          }
        ];
      },
      useExitPresence: () => ({ present: true, closing: false }),
      DROPDOWN_EXIT_MS: 150,
      useAnchorFollow: ({ onAnchorMove }) => {
        move = onAnchorMove;
      }
    }
  );
  panelStore.draw(() =>
    hook({
      open: true,
      anchorRef: { current: null },
      panelRef,
      onClose: () => undefined,
      gutter: MENU_GUTTER_PX,
      ...options
    })
  );
  return { panelRef, published, move, window };
}

function actionOptions(props = {}) {
  const declaration = findSoleNode(
    actionMenuSource,
    'ActionMenu declaration',
    (node) => ts.isVariableDeclaration(node) && node.name.getText(actionMenuSource) === 'ActionMenu'
  ).initializer;
  const statements = declaration.body.statements;
  const hookIndex = statements.findIndex((node) =>
    node.getText(actionMenuSource).includes('useAnchoredPanel(')
  );
  assert.ok(hookIndex >= 0);
  let options;
  bindLifted(
    `(${declaration.parameters.map((node) => node.getText(actionMenuSource)).join(',')}) => {
      ${statements
        .slice(0, hookIndex + 1)
        .map((node) => node.getText(actionMenuSource))
        .join('\n')}
    }`,
    {
      useRef: (current) => ({ current }),
      useCallback: (callback) => callback,
      ...widthModule,
      MENU_GUTTER_PX,
      useAnchoredPanel: (value) => {
        options = value;
        return { present: false, closing: false, position: {}, anchorWidth: 0 };
      }
    }
  )({ isOpen: true, onClose: () => undefined, ...props });
  const { panelRef, ...rest } = options;
  assert.equal(panelRef.current, null);
  return rest;
}

test('record Actions keeps its first horizontal placement when the panel mounts', () => {
  const f = placement(actionOptions());
  const anchor = { top: 300, bottom: 344, left: 60, right: 297, width: 237, height: 44 };
  f.move(anchor);
  assert.equal(f.published[0].left, 60);
  f.panelRef.current = { offsetWidth: 237, offsetHeight: 146 };
  f.move(anchor);
  assert.equal(f.published[1].left, 60);
  for (const position of f.published) assert.equal(position.left + 237, 297);
});

test('Actions width variants retain alignment at both viewport edges', () => {
  for (const [width, triggerWidth, measuredWidth, fontSize] of [
    [undefined, 237, 237, '16px'],
    ['w-40', 44, 160, '16px'],
    ['w-56', 44, 224, '16px'],
    ['w-[200px]', 44, 200, '16px'],
    ['w-[12rem]', 44, 192, '16px'],
    ['w-40', 44, 200, '20px'],
    ['w-40', 237.25, 237.25, '16px']
  ]) {
    for (const align of ['left', 'right']) {
      for (const left of [2, 390 - triggerWidth - 2]) {
        const f = placement(actionOptions({ width, align }), {
          getComputedStyle: () => ({ fontSize })
        });
        const anchor = {
          top: 300,
          bottom: 344,
          left,
          right: left + triggerWidth,
          width: triggerWidth,
          height: 44
        };
        f.move(anchor);
        f.panelRef.current = { offsetWidth: measuredWidth, offsetHeight: 146 };
        f.move(anchor);
        assert.equal(f.published[0].left, f.published[1].left, `${width}/${align}/${left}`);
        for (const position of f.published) {
          assert.ok(position.left >= 8);
          assert.ok(position.left + measuredWidth <= 382);
        }
      }
    }
  }
});

test('panel width estimates are optional and positive measurements take precedence', () => {
  const anchor = { top: 300, bottom: 344, left: 60, right: 297, width: 237, height: 44 };
  let calls = 0;
  const f = placement({
    align: 'right',
    initialWidth: () => {
      calls += 1;
      return 237;
    }
  });
  f.move(anchor);
  f.panelRef.current = { offsetWidth: 0, offsetHeight: 146 };
  f.move(anchor);
  assert.equal(calls, 2);
  assert.equal(f.published[0].left, 60);
  assert.equal(f.published[1].left, 60);
  f.panelRef.current.offsetWidth = 224;
  f.move(anchor);
  assert.equal(calls, 2, 'measured layout does not call the estimate');
  assert.equal(f.published[2].left, 73);

  for (const initialWidth of [
    undefined,
    ...[-1, NaN, Infinity, -Infinity, 0].map((value) => () => value)
  ]) {
    const fallback = placement({ align: 'right', initialWidth });
    fallback.move(anchor);
    assert.equal(fallback.published[0].left, 297);
  }
  const defaultPanel = placement();
  defaultPanel.move(anchor);
  assert.equal(defaultPanel.published[0].left, 60, 'default alignment stays left');
  assert.equal(defaultPanel.published[0].top, 348, 'default gap stays four pixels');
});

test('custom placement receives the same space and document offsets are added once', () => {
  const anchor = { top: 300, bottom: 344, left: 60, right: 297, width: 237, height: 44 };
  const spaces = [];
  const f = placement(
    {
      place: (space) => {
        spaces.push(space);
        return { left: 20, top: 40, openUpward: true, availableHeight: 180 };
      }
    },
    { scrollX: 31, scrollY: 3642 }
  );
  f.move(anchor);
  assert.deepEqual(spaces[0], {
    anchor,
    panelWidth: 0,
    panelHeight: 0,
    viewportWidth: 390,
    viewportHeight: 844,
    gutter: 8
  });
  assert.deepEqual(f.published[0], { left: 51, top: 3682, openUpward: true, availableHeight: 180 });
  f.panelRef.current = { offsetWidth: 100, offsetHeight: 200 };
  f.move(anchor);
  assert.deepEqual(spaces[1], { ...spaces[0], panelWidth: 100, panelHeight: 200 });
});

test('Actions follows later size and anchor changes with nonzero document scrolling', () => {
  const f = placement(actionOptions(), { scrollX: 31, scrollY: 3642 });
  const anchor = { top: 300, bottom: 344, left: 60, right: 297, width: 237, height: 44 };
  f.move(anchor);
  f.panelRef.current = {
    offsetWidth: 237,
    offsetHeight: 146,
    scrollHeight: 146,
    clientHeight: 146,
    style: {}
  };
  f.move(anchor);
  for (const position of f.published) {
    assert.equal(position.left - f.window.scrollX, 60);
    assert.equal(position.top - f.window.scrollY, 348);
  }
  f.panelRef.current.offsetWidth = 250;
  f.move(anchor);
  assert.equal(f.published[2].left - 31, 47);
  f.move({ ...anchor, left: 80, right: 317 });
  assert.equal(f.published[3].left - 31, 67);
  f.move({ ...anchor, top: 750, bottom: 794 });
  assert.equal(f.published[4].openUpward, true);
  assert.equal(f.published[4].top - 3642, 600);
  Object.assign(f.panelRef.current, { offsetHeight: 900, scrollHeight: 900, clientHeight: 900 });
  f.move({ ...anchor, top: 750, bottom: 794 });
  assert.equal(f.published[5].top - 3642, 8);
  // 750 px above the trigger, less the 4 px gap and the 8 px gutter: the panel is cut to that
  // room and scrolls, instead of sliding down over its trigger.
  assert.equal(f.published[5].availableHeight, 738);
  assert.equal(f.panelRef.current.style.maxHeight, '738px');
});

test('shared dropdown width resolution preserves tokens, units and fallbacks', () => {
  const { window } = placement();
  const { resolveDropdownWidthToPx } = widthModule;
  for (const [width, expected] of [
    [undefined, 44],
    ['', 44],
    ['w-40', 160],
    ['w-56', 224],
    ['other w-56 rounded', 224],
    ['w-[210.5px]', 210.5],
    ['w-[12rem]', 192],
    ['280px', 280],
    ['18rem', 288],
    ['50%', 195],
    ['50vw', 195],
    ['123', 123],
    ['w-auto', 44],
    ['unrecognized', 44],
    ['w-full', 358],
    ['w-screen', 358]
  ])
    assert.equal(resolveDropdownWidthToPx(width, 44), expected, String(width));
  window.getComputedStyle = () => ({ fontSize: '20px' });
  assert.equal(resolveDropdownWidthToPx('w-40', 44), 200);
  assert.equal(resolveDropdownWidthToPx('12rem', 44), 240);
  window.getComputedStyle = () => ({ fontSize: 'invalid' });
  assert.equal(resolveDropdownWidthToPx('w-40', 44), 160);
  assert.equal(resolveDropdownWidthToPx('w-full', 500), 500);
  assert.equal(resolveDropdownWidthToPx('w-[500px]', 44), 500);
});

function getComponent(source, name) {
  return findSoleNode(
    source,
    `${name} component`,
    (node) => ts.isFunctionDeclaration(node) && node.name?.text === name
  );
}

const sharedSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx',
  ts.ScriptKind.TSX
);
const activitySource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx',
  ts.ScriptKind.TSX
);
const persistentLoginHostSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/PersistentLoginHost.tsx',
  ts.ScriptKind.TSX
);
const persistentPlatformSources = [
  ['SteamPersistentLogin', 'Steam', 'usePersistentSteamAuth', 'SteamAuthModal'],
  ['EpicPersistentLogin', 'Epic', 'usePersistentEpicAuth', 'EpicAuthModal'],
  ['XboxPersistentLogin', 'Xbox', 'usePersistentXboxAuth', 'XboxAuthModal']
].map(([name, service, hook, modal]) => ({
  name,
  service,
  hook,
  modal,
  source: parseSource(
    `src/components/features/management/schedules/scheduled-prefill/login/${name}.tsx`,
    ts.ScriptKind.TSX
  )
}));
const challengeSignalRSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/usePersistentLoginChallengeSignalR.ts'
);
const containerModalSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillContainerModal.tsx',
  ts.ScriptKind.TSX
);
const persistentPlatformUiSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/scheduledPrefillPlatformUi.ts'
);
const baseKey = 'management.schedules.services.scheduledPrefill.config';
const record = (id = '00000000-0000-4000-8000-000000000001', patch = {}) => ({
  id,
  name: 'Evening',
  enabled: true,
  intervalHours: 24,
  customSchedule: null,
  preset: 'All',
  selectedAppIds: ['10', 'not-in-library'],
  topCount: null,
  operatingSystems: ['Windows'],
  force: false,
  maxConcurrency: { mode: 'Auto' },
  notificationMode: 'all',
  notificationDisplayMode: 'full',
  ...patch
});
const configuration = (records = [record()]) => ({
  version: 7,
  maxServiceRuntime: '01:00:00',
  stallTimeout: '00:05:00',
  persistenceMode: 'keepAcrossRestart',
  ...Object.fromEntries(
    order.map((key, index) => [
      key,
      {
        serviceId: ['Steam', 'Epic', 'Xbox', 'BattleNet', 'Riot'][index],
        persistenceMode: null,
        schedules: key === 'steam' ? records : []
      }
    ])
  )
});
const arrow = (source, name, bindings) => {
  assert.ok(source.statements.length > 0);
  assert.equal(source.parseDiagnostics.length, 0);
  const declaration = findSoleNode(
    source,
    name,
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
  );
  const expression = ts.isCallExpression(declaration.initializer)
    ? declaration.initializer.arguments[0]
    : declaration.initializer;
  return bindLifted(expression.getText(source), bindings);
};
const effect = (source, token, bindings) =>
  bindLifted(liftHookCallback(source.fileName, 'useEffect', token), bindings);
const walk = (node, type) => [
  ...(node?.type === type ? [node] : []),
  ...(node?.children ?? []).flatMap((child) => walk(child, type))
];
const textOf = (node) =>
  typeof node === 'string' ? node : (node?.children ?? []).map(textOf).join('');
let actionId = 0;
const actionMenuGroup = component(actionMenuSource, 'ActionMenuGroup', {
  useId: () => `action-group-${++actionId}`
});
const actionMenuDivider = component(actionMenuSource, 'ActionMenuDivider', {});
const primitives = {
  useTranslation: () => ({ t: (key) => key }),
  Button: 'Button',
  ActionMenu: 'ActionMenu',
  ActionMenuGroup: actionMenuGroup,
  ActionMenuDivider: actionMenuDivider,
  ActionMenuItem: 'ActionMenuItem',
  ActionMenuDangerItem: 'ActionMenuDangerItem',
  LoadingSpinner: 'LoadingSpinner',
  ChevronDown: 'ChevronDown',
  StatusDot: 'StatusDot',
  useFormattedDateTime: (value) => value,
  formatLastRun: (value) => value,
  ScheduleIntervalPicker: 'ScheduleIntervalPicker',
  useState: (initial) => [initial, () => undefined],
  useRef: (current) => ({ current }),
  useId: () => `action-panel-${++actionId}`,
  SCHEDULED_PREFILL_PLATFORM_UI: { steam: { icon: 'SteamIcon', rowClassName: 'steam' } }
};

test('ActionMenu optional semantics preserve default consumers and native command buttons', () => {
  const render = component(actionMenuSource, 'ActionMenu', {
    useRef: (current) => ({ current }),
    useCallback: (callback) => callback,
    useEffect: () => undefined,
    useAnchoredPanel: () => ({
      present: true,
      closing: false,
      position: { top: 20, left: 30 },
      anchorWidth: 40
    }),
    resolveDropdownWidthToPx: () => 160,
    getFocusable: () => [],
    MENU_GUTTER_PX,
    ActionMenuFocusContext: { Provider: ({ children }) => children },
    createPortal: (node) => node,
    document: { body: {} }
  });
  const draw = (props = {}) =>
    render({
      isOpen: true,
      onClose: () => undefined,
      trigger: h('button', { type: 'button' }, 'Open'),
      children: h('button', { type: 'button' }, 'Command'),
      ...props
    });
  const panel = (tree) =>
    walk(tree, 'div').find((node) => node.props.className?.includes('am-dropdown'));

  const ordinary = panel(draw());
  assert.equal(ordinary.props.id, undefined);
  assert.equal(ordinary.props.role, undefined);
  assert.equal(ordinary.props['aria-label'], undefined);

  const named = panel(draw({ id: 'scheduled-actions', 'aria-label': 'Actions' }));
  assert.equal(named.props.id, 'scheduled-actions');
  assert.equal(named.props.role, 'group');
  assert.equal(named.props['aria-label'], 'Actions');
  assert.ok(
    [...walk(named, 'div'), ...walk(named, 'button')].every(
      (node) => node.props.role !== 'menu' && node.props.role !== 'menuitem'
    )
  );

  const item = component(actionMenuSource, 'ActionMenuItem', {
    ActionMenuFocusContext: {},
    useContext: () => null
  })({
    onClick: () => undefined,
    children: 'Command'
  });
  const danger = component(actionMenuSource, 'ActionMenuDangerItem', {
    ActionMenuFocusContext: {},
    useContext: () => null
  })({
    onClick: () => undefined,
    children: 'Delete'
  });
  assert.equal(item.type, 'button');
  assert.equal(item.props.role, undefined);
  assert.equal(danger.type, 'button');
  assert.equal(danger.props.role, undefined);

  const defaultDivider = actionMenuDivider({});
  const semanticDivider = actionMenuDivider({ semantic: true });
  assert.equal(defaultDivider.props.role, undefined);
  assert.equal(defaultDivider.props['aria-orientation'], undefined);
  assert.equal(semanticDivider.props.role, 'separator');
  assert.equal(semanticDivider.props['aria-orientation'], 'horizontal');
});

test('all selected source modules parse nonempty production code', () => {
  for (const source of [
    detailSource,
    panelSource,
    platformSectionSource,
    configModalSource,
    gameSelectionSource,
    persistentCardSource,
    progressCardSource,
    actionMenuSource,
    containerSource,
    sharedSource,
    activitySource,
    containerSignalRSource,
    challengeSignalRSource,
    containerModalSource
  ]) {
    assert.ok(source.statements.length > 0, source.fileName);
    assert.equal(source.parseDiagnostics.length, 0, source.fileName);
  }
  assert.match(schedulesCss, /overscroll-behavior: contain/);
  assert.match(prefillCss, /prefill/);
});

test('selection login and discard copy stays aligned across English and Chinese', () => {
  const config = (locale) => locale.management.schedules.services.scheduledPrefill.config;
  const scheduled = (locale) => config(locale).selectedGames;
  const serviceKeys = ['steam', 'epic', 'xbox', 'battleNet', 'riot'];

  assert.deepEqual(
    {
      run: config(en).records.run,
      addSchedule: config(en).records.addSchedule,
      runAll: config(en).runAll
    },
    { run: 'Run schedule', addSchedule: 'Add schedule', runAll: 'Run all' }
  );
  assert.deepEqual(
    {
      run: config(zh).records.run,
      addSchedule: config(zh).records.addSchedule,
      runAll: config(zh).runAll
    },
    { run: '运行计划', addSchedule: '添加计划', runAll: '全部运行' }
  );
  // Add and Manage container left the row menu, so their per-service labels have no use.
  for (const locale of [en, zh]) {
    for (const removed of ['manageContainer', 'menuAdd', 'addForService']) {
      assert.equal(removed in config(locale).records, false, removed);
    }
    assert.equal('modalDescription' in config(locale), false);
  }
  assert.equal(
    scheduled(en).signInToSelectGames,
    'Log in to {{service}} first. Use Log in on its row under Services.'
  );
  assert.equal(
    scheduled(zh).signInToSelectGames,
    '请先登录 {{service}}。在“服务”下该服务所在行点击“登录”。'
  );
  assert.deepEqual(
    serviceKeys.map((serviceKey) =>
      scheduled(en).signInToSelectGames.replace('{{service}}', config(en).services[serviceKey])
    ),
    [
      'Log in to Steam first. Use Log in on its row under Services.',
      'Log in to Epic first. Use Log in on its row under Services.',
      'Log in to Xbox first. Use Log in on its row under Services.',
      'Log in to Battle.net first. Use Log in on its row under Services.',
      'Log in to Riot first. Use Log in on its row under Services.'
    ]
  );
  assert.deepEqual(
    {
      containerModalDescription: config(en).containerModalDescription,
      activityDescription: config(en).activityDescription,
      deleteBody: config(en).records.deleteBody,
      requiresPersistentContainer: scheduled(en).requiresPersistentContainer,
      workflow: config(en).persistentContainers.workflow,
      runNow: en.management.schedules.runNow
    },
    {
      containerModalDescription: 'This container is shared by all {{service}} schedules.',
      activityDescription: 'What is downloading now, and how recent runs ended.',
      deleteBody: 'Deletes this saved schedule. It does not stop or delete the service container.',
      requiresPersistentContainer:
        'Start the container first. Use Start on its row under Services.',
      workflow: {
        stopped:
          'Start the shared service container, then sign in to choose games for this schedule.',
        needsLogin: 'Sign in to the shared service container to choose games for this schedule.',
        selectGames: 'Choose games for this schedule, then save it.',
        ready: 'The shared service container is ready. Save this schedule before running it.'
      },
      runNow: 'Run Now'
    }
  );
  assert.deepEqual(
    {
      containerModalDescription: config(zh).containerModalDescription,
      activityDescription: config(zh).activityDescription,
      deleteBody: config(zh).records.deleteBody,
      requiresPersistentContainer: scheduled(zh).requiresPersistentContainer,
      workflow: config(zh).persistentContainers.workflow,
      runNow: zh.management.schedules.runNow
    },
    {
      containerModalDescription: '此容器由 {{service}} 的所有计划共享。',
      activityDescription: '当前正在下载的内容，以及最近运行的结果。',
      deleteBody: '删除此已保存的计划，不会停止或删除该服务的容器。',
      requiresPersistentContainer: '请先启动容器。在“服务”下该服务所在行点击“启动”。',
      workflow: {
        stopped: '启动共享服务容器并登录，再为此计划选择游戏。',
        needsLogin: '登录共享服务容器，再为此计划选择游戏。',
        selectGames: '为此计划选择游戏，然后保存。',
        ready: '共享服务容器已就绪。请先保存此计划，再运行它。'
      },
      runNow: '立即运行'
    }
  );
  for (const locale of [en, zh]) {
    assert.deepEqual(
      [...scheduled(locale).signInToSelectGames.matchAll(/\{\{([^}]+)\}\}/g)].map(
        (match) => match[1]
      ),
      ['service']
    );
    assert.equal('requiresLogin' in scheduled(locale), false);
    assert.deepEqual(Object.keys(locale.prefill.gameSelection.discardChanges), [
      'confirmTitle',
      'confirmBody',
      'confirmButton'
    ]);
  }
  assert.equal(configModalSource.text.includes('selectedGames.requiresLogin'), false);
  assert.equal([...detailSource.text.matchAll(/records\.menuAdd/g)].length, 0);
  assert.equal([...detailSource.text.matchAll(/records\.addForService/g)].length, 0);
});

function createGamePicker(overrides = {}) {
  const runtime = hooks();
  const closed = [];
  const saved = [];
  const notices = [];
  const render = component(gameSelectionSource, 'GameSelectionModal', {
    ...runtime,
    useTranslation: () => ({ t: (key) => key }),
    useErrorHandler: () => ({ notifyError: (...args) => notices.push(args) }),
    noAutofill: {},
    Modal: 'Modal',
    Button: 'Button',
    Tooltip: 'Tooltip',
    Badge: 'Badge',
    Alert: 'Alert',
    CollapsibleRegion: 'CollapsibleRegion',
    CustomScrollbar: 'CustomScrollbar',
    SearchInput: 'SearchInput',
    Check: 'Check',
    Gamepad2: 'Gamepad2',
    Import: 'Import',
    Database: 'Database',
    LoadingSpinner: 'LoadingSpinner',
    ConfirmationModal: 'ConfirmationModal',
    EmptyState: 'EmptyState',
    resolveCacheStatus,
    shownGameName,
    failedWith,
    sameStoredValue,
    changeFailure,
    isUnansweredError: () => false
  });
  const props = {
    opened: true,
    onClose: () => closed.push(true),
    serviceId: 'steam',
    games: [
      { appId: '1', name: 'One' },
      { appId: '2', name: 'Two' }
    ],
    selectedAppIds: ['1'],
    onSave: async (selectedIds) => saved.push(selectedIds),
    confirmDiscard: true,
    ...overrides
  };

  runtime.render(render, props);
  let tree = runtime.render(render, props);
  const draw = () => {
    tree = runtime.render(render, props);
    return tree;
  };
  const button = (label) =>
    walk(tree, 'Button')
      .filter((node) => textOf(node) === label)
      .at(-1);
  return {
    runtime,
    props,
    closed,
    saved,
    notices,
    draw,
    tree: () => tree,
    button,
    row: (appId) => walk(tree, 'Button').find((node) => node.props['data-game-app-id'] === appId),
    modal: () => walk(tree, 'Modal')[0],
    confirmation: () => walk(tree, 'ConfirmationModal').find((node) => node.props.opened === true)
  };
}

test('dirty scheduled picker dismissal keeps choices until discard is confirmed', () => {
  const picker = createGamePicker();
  picker.row('2').props.onClick();
  picker.draw();
  picker.button('common.cancel').props.onClick();
  picker.draw();

  assert.deepEqual(picker.closed, []);
  assert.ok(picker.confirmation());
});

test('clean and reverted scheduled picker dismissals close without a discard decision', () => {
  const clean = createGamePicker();
  clean.modal().props.onClose();
  clean.draw();
  assert.deepEqual(clean.closed, [true]);
  assert.equal(clean.confirmation(), undefined);

  const reverted = createGamePicker();
  reverted.row('2').props.onClick();
  reverted.draw();
  reverted.row('2').props.onClick();
  reverted.draw();
  reverted.modal().props.onClose();
  reverted.draw();
  assert.deepEqual(reverted.closed, [true]);
  assert.equal(reverted.confirmation(), undefined);
});

test('discard decline retains the picker draft and confirmation closes only the picker', () => {
  const picker = createGamePicker();
  picker.row('2').props.onClick();
  picker.draw();
  picker.button('common.cancel').props.onClick();
  picker.draw();
  picker.confirmation().props.onClose();
  picker.draw();
  assert.equal(picker.row('2').props['aria-pressed'], true);
  assert.deepEqual(picker.closed, []);

  picker.modal().props.onClose();
  picker.draw();
  picker.confirmation().props.onConfirm();
  picker.draw();
  assert.deepEqual(picker.closed, [true]);
  assert.deepEqual(picker.saved, []);
});

test('saving the scheduled picker bypasses discard while pending and failed saves stay guarded', async () => {
  const saved = createGamePicker();
  saved.row('2').props.onClick();
  saved.draw();
  await saved.button('prefill.gameSelection.saveSelection').props.onClick();
  saved.draw();
  assert.deepEqual(saved.saved, [['1', '2']]);
  assert.deepEqual(saved.closed, [true]);
  assert.equal(saved.confirmation(), undefined);

  const pendingSave = deferred();
  const pending = createGamePicker({ onSave: () => pendingSave.promise });
  pending.row('2').props.onClick();
  pending.draw();
  const saving = pending.button('prefill.gameSelection.saveSelection').props.onClick();
  pending.draw();
  assert.notEqual(pending.button('common.cancel').props.disabled, true);
  pending.modal().props.onClose();
  pending.draw();
  assert.deepEqual(pending.closed, []);
  pendingSave.resolve();
  await saving;
  pending.draw();
  assert.deepEqual(pending.closed, [true]);

  const failed = createGamePicker({
    onSave: async () => {
      throw new Error('save failed');
    }
  });
  failed.row('2').props.onClick();
  failed.draw();
  await failed.button('prefill.gameSelection.saveSelection').props.onClick();
  failed.draw();
  assert.equal(failed.notices.length, 1);
  failed.button('common.cancel').props.onClick();
  failed.draw();
  assert.ok(failed.confirmation());
});

test('selection membership alone owns scheduled picker dirtiness', () => {
  const clear = createGamePicker();
  clear.button('common.clear').props.onClick();
  clear.draw();
  clear.modal().props.onClose();
  clear.draw();
  assert.ok(clear.confirmation());

  const all = createGamePicker();
  all.button('common.selectAll').props.onClick();
  all.draw();
  all.modal().props.onClose();
  all.draw();
  assert.ok(all.confirmation());

  const imported = createGamePicker();
  imported.button('prefill.gameSelection.importAppIds').props.onClick();
  imported.draw();
  walk(imported.tree(), 'textarea')[0].props.onChange({ target: { value: '2' } });
  imported.draw();
  imported.button('prefill.gameSelection.import').props.onClick();
  imported.draw();
  imported.modal().props.onClose();
  imported.draw();
  assert.ok(imported.confirmation());

  const swapped = createGamePicker();
  swapped.row('1').props.onClick();
  swapped.draw();
  swapped.row('2').props.onClick();
  swapped.draw();
  swapped.props.selectedAppIds = ['1', '1'];
  swapped.props.games = [...swapped.props.games].reverse();
  swapped.draw();
  assert.equal(swapped.row('1').props['aria-pressed'], false);
  assert.equal(swapped.row('2').props['aria-pressed'], true);
  swapped.modal().props.onClose();
  swapped.draw();
  assert.ok(swapped.confirmation());

  const unknown = createGamePicker({ games: [], selectedAppIds: ['unknown'] });
  unknown.modal().props.onClose();
  unknown.draw();
  assert.deepEqual(unknown.closed, [true]);
  assert.equal(unknown.confirmation(), undefined);
});

test('scheduled picker closure resets its discard owner for the next opening', () => {
  const picker = createGamePicker();
  picker.row('2').props.onClick();
  picker.draw();
  picker.modal().props.onClose();
  picker.draw();
  assert.ok(picker.confirmation());

  picker.props.opened = false;
  picker.draw();
  assert.equal(picker.confirmation(), undefined);
  picker.props.selectedAppIds = ['2'];
  picker.props.opened = true;
  picker.draw();
  picker.draw();
  picker.modal().props.onClose();
  picker.draw();
  assert.deepEqual(picker.closed, [true]);
  assert.equal(picker.confirmation(), undefined);
});

test('ordinary picker policy keeps direct dismissal and its independent cache confirmation', () => {
  for (const confirmDiscard of [undefined, false]) {
    const picker = createGamePicker({ confirmDiscard });
    picker.row('2').props.onClick();
    picker.draw();
    picker.button('common.cancel').props.onClick();
    picker.draw();
    assert.deepEqual(picker.closed, [true]);
    assert.equal(picker.confirmation(), undefined);
  }

  const clearCalls = [];
  const picker = createGamePicker({
    confirmDiscard: false,
    cachedAppIds: ['1'],
    onClearAllCache: async () => clearCalls.push(true)
  });
  picker.button('prefill.gameSelection.clearAllCached').props.onClick();
  picker.draw();
  const confirmation = picker.confirmation();
  assert.equal(confirmation.props.title, 'prefill.confirm.clearDbTitle');
  confirmation.props.onConfirm();
  assert.deepEqual(clearCalls, [true]);
});

test('the picker shows a game without a name by its app id, on one line', () => {
  const picker = createGamePicker({
    games: [
      { appId: 'Zed-ID', name: 'Zed' },
      { appId: 'Hidden-ID', name: '' },
      { appId: 'Ace-ID', name: 'Ace' }
    ],
    selectedAppIds: []
  });
  assert.equal(textOf(picker.row('Hidden-ID')), 'prefill.log.unnamedApp');
  assert.equal(textOf(picker.row('Zed-ID')).includes('prefill.gameSelection.appId'), true);
  const order = () =>
    walk(picker.tree(), 'Button')
      .map((node) => node.props['data-game-app-id'])
      .filter(Boolean);
  assert.deepEqual(order(), ['Ace-ID', 'Hidden-ID', 'Zed-ID']);

  walk(picker.tree(), 'SearchInput')[0].props.onChange({ target: { value: 'log.UNNAMEDapp' } });
  picker.draw();
  picker.draw();
  assert.deepEqual(order(), ['Hidden-ID']);
});

test('the run card names a game without a name by its app number', () => {
  for (const name of ['', null, undefined]) {
    const run = runningRun();
    run.snapshot.currentItem = { appId: '620980', name, bytesTransferred: 0, totalBytes: 100 };
    assert.ok(
      runCard(run).includes('prefill.log.unnamedApp {&quot;appId&quot;:&quot;620980&quot;}'),
      `the card names no game when its name is ${JSON.stringify(name)}`
    );
  }
});

const rowContainers = (patch = {}) => ({
  containersByServiceKey: new Map(),
  persistentContainers: [],
  persistentError: null,
  actions: {},
  errors: {},
  errorActions: {},
  authenticatingServiceKeys: [],
  handleStartPersistent: async () => undefined,
  ...patch
});
const rowBindings = {
  ...primitives,
  RowActionsMenu: ({ children, ...props }) => ({
    type: 'RowActionsMenu',
    props,
    children: [children[0]()].flat(Infinity).filter((child) => child != null && child !== false)
  }),
  usePersistentLoginStoreState: () => ({ error: null }),
  getPersistentLoginFailure: (state) => state.error,
  getPersistentServiceId: (serviceKey) => serviceKey,
  getScheduledPrefillServiceStatus: () => ({
    container: 'running',
    account: 'loggedIn',
    next: 'manage'
  }),
  getScheduledPrefillStatusFact: (status) => ({ busy: false, tone: null, label: status }),
  formatIntervalLabel: (hours) => `${hours}h`,
  SCHEDULED_PREFILL_BUTTON_SIZE: 'md'
};

test('row menu runs first, then edits, toggles, duplicates and deletes with no service items', () => {
  for (const enabled of [true, false]) {
    for (const disabled of [true, false]) {
      const calls = [];
      const props = {
        serviceKey: 'steam',
        serviceId: 'Steam',
        scheduleId: record().id,
        label: 'Evening',
        enabled,
        containers: rowContainers(),
        disabled,
        enablePending: false,
        intervalHours: 24,
        customSchedule: null,
        nextTiming: '',
        nextRunUtc: null,
        lastRunUtc: null,
        isRunning: false,
        runDisabled: false,
        runPending: false,
        triggerRef: () => undefined,
        ...Object.fromEntries(
          ['onRun', 'onOpen', 'onDuplicate', 'onDelete', 'onToggleEnabled'].map((name) => [
            name,
            (...args) => calls.push([name, ...args])
          ])
        ),
        onIntervalChange: () => undefined,
        onCustomScheduleChange: () => undefined
      };
      const render = component(detailSource, 'ScheduledPrefillServiceScheduleRow', rowBindings);
      const menu = walk(render(props), 'RowActionsMenu')[0];
      const fragment = menu.children[0];
      const items = fragment.children.filter((node) => node.type === 'ActionMenuItem');
      const danger = fragment.children.at(-1);

      assert.equal(menu.props['aria-label'], 'management.actions.menuLabel');
      assert.equal(menu.props.disabled, disabled);
      assert.equal(walk(fragment, 'div').filter((node) => node.props.role === 'group').length, 0);
      assert.deepEqual(
        fragment.children.map((node) => node.type),
        [
          'ActionMenuItem',
          'ActionMenuItem',
          'ActionMenuItem',
          'ActionMenuItem',
          'div',
          'ActionMenuDangerItem'
        ]
      );
      assert.equal(fragment.children[4].props.role, 'separator');
      // A disabled Run carries its reason under the label, so only the label is compared.
      assert.ok(textOf(items[0]).startsWith(`${baseKey}.records.run`));
      assert.deepEqual(
        items.slice(1).map(textOf),
        ['records.edit', 'records.' + (enabled ? 'disable' : 'enable'), 'records.duplicate'].map(
          (key) => baseKey + '.' + key
        )
      );
      assert.equal(textOf(danger), `${baseKey}.records.delete`);
      const labels = fragment.children.map(textOf).join('|');
      for (const removed of ['menuAdd', 'manageContainer', 'addForService'])
        assert.equal(labels.includes(removed), false, removed);

      menu.props.triggerRef({ focus: () => calls.push(['focus']) });
      const commands = [...items, danger];
      if (disabled) {
        assert.ok(commands.every((item) => item.props.disabled));
        commands.forEach((item) => item.props.onClick());
        assert.deepEqual(calls, []);
        continue;
      }

      assert.equal(items[0].props.disabled, !enabled);
      commands.filter((item) => !item.props.disabled).forEach((item) => item.props.onClick());
      const expected = [
        ...(enabled ? [['onRun', 'Steam', record().id, 'Evening']] : []),
        ['onOpen', 'steam', record().id],
        ['onToggleEnabled', 'steam', record().id],
        ['onDuplicate', 'steam', record().id],
        ['onDelete', 'steam', record().id]
      ].flatMap((call) => [['focus'], call]);
      assert.deepEqual(calls, expected);
    }
  }
});

test('a service row shows its error only when the failed action was Start', () => {
  const render = component(detailSource, 'ScheduledPrefillServiceRow', {
    ...rowBindings,
    getScheduledPrefillServiceStatus: () => ({
      container: 'stopped',
      account: 'checkedAfterStart',
      next: 'start'
    })
  });
  const alertFor = (errorActions) =>
    walk(
      render({
        serviceKey: 'steam',
        containers: rowContainers({
          errors: { steam: { text: 'Start failed', attempt: 1 } },
          errorActions
        }),
        disabled: false,
        onOpen: () => undefined
      }),
      'p'
    ).filter((node) => node.props.role === 'alert');
  assert.deepEqual(alertFor({ steam: 'start' }).map(textOf), ['Start failed']);
  for (const action of ['stop', 'login', 'logout', undefined])
    assert.deepEqual(alertFor(action === undefined ? {} : { steam: action }), [], String(action));
});

test('service status reads container, account and next step for every container state', () => {
  const status = arrow(persistentPlatformUiSource, 'getScheduledPrefillServiceStatus', {
    isScheduledPrefillAnonymousService: (serviceKey) =>
      serviceKey === 'battleNet' || serviceKey === 'riot'
  });
  const running = (patch = {}) => ({
    isRunning: true,
    isAuthenticated: false,
    needsRelogin: false,
    activeRunCount: 0,
    ...patch
  });
  const input = (patch = {}) => ({
    container: undefined,
    listLoaded: true,
    listFailed: false,
    action: null,
    authenticating: false,
    loginError: null,
    ...patch
  });
  const rows = [
    [
      'stopped account service',
      'steam',
      { container: { isRunning: false } },
      'stopped',
      'checkedAfterStart',
      'start'
    ],
    [
      'running not authenticated',
      'steam',
      { container: running() },
      'running',
      'loginRequired',
      'logIn'
    ],
    [
      'needs relogin, not authenticated',
      'steam',
      { container: running({ needsRelogin: true }) },
      'running',
      'loginExpired',
      'logIn'
    ],
    [
      'needs relogin, still authenticated',
      'steam',
      { container: running({ isAuthenticated: true, needsRelogin: true }) },
      'running',
      'loggedIn',
      'manage'
    ],
    [
      'sign-in state could not be read',
      'steam',
      { container: running({ authUnknown: true }) },
      'running',
      'unknown',
      'manage'
    ],
    [
      'sign-in state read and not signed in',
      'steam',
      { container: running({ authUnknown: false }) },
      'running',
      'loginRequired',
      'logIn'
    ],
    [
      'login error',
      'steam',
      { container: running(), loginError: 'Bad code' },
      'running',
      'loginFailed',
      'logIn'
    ],
    ['anonymous running', 'riot', { container: running() }, 'running', 'notNeeded', 'manage'],
    [
      'list failed before any read',
      'steam',
      { listLoaded: false, listFailed: true },
      'unknown',
      'unknown',
      'manage'
    ],
    ['list not read yet', 'steam', { listLoaded: false }, 'checking', 'checking', 'manage'],
    [
      'start pending',
      'steam',
      { container: { isRunning: false }, action: 'start' },
      'starting',
      'checkedAfterStart',
      'start'
    ],
    ['list read, no container', 'steam', {}, 'stopped', 'checkedAfterStart', 'start']
  ];
  for (const [label, serviceKey, patch, container, account, next] of rows)
    assert.deepEqual(status(serviceKey, input(patch)), { container, account, next }, label);
});

test('focused composition contains only record controls and disables leaves for an off record', () => {
  const section = component(platformSectionSource, 'ScheduledPrefillPlatformSection', {
    useTranslation: primitives.useTranslation,
    useRef: primitives.useRef,
    Button: 'Button',
    Badge: 'Badge',
    Tooltip: 'Tooltip',
    ScheduledPrefillGameFields: 'GameFields',
    ScheduledPrefillDownloadFields: 'DownloadFields',
    ScheduledPrefillNotificationFields: 'NotificationFields',
    ScheduledPrefillScheduleFields: 'ScheduleFields'
  });
  const panel = component(panelSource, 'ScheduledPrefillPlatformsPanel', {
    useTranslation: primitives.useTranslation,
    FormField: ({ children }) => children[0]({ id: 'name' }),
    TextInput: 'TextInput',
    ToggleSwitch: 'ToggleSwitch',
    noAutofill: {},
    ScheduledPrefillPlatformSection: section
  });
  const changes = [];
  const tree = panel({
    serviceKey: 'steam',
    config: record(undefined, { enabled: false }),
    gameSelectionLoading: false,
    gameSelectionBlocked: null,
    onChange: (value) => changes.push(value),
    onSelectGames: () => undefined,
    onClearGames: () => undefined
  });
  assert.equal(walk(tree, 'TextInput')[0].props.disabled, undefined);
  assert.equal(walk(tree, 'ToggleSwitch')[0].props.disabled, undefined);
  for (const tag of ['GameFields', 'DownloadFields', 'NotificationFields', 'ScheduleFields'])
    assert.equal(walk(tree, tag)[0].props.disabled, true);
  assert.equal(walk(tree, 'ActionMenu').length, 0);
  assert.equal(walk(tree, 'PersistentCard').length, 0);
  assert.equal(walk(tree, 'Downloads').length, 0);
  walk(tree, 'ToggleSwitch')[0].props.onChange('true');
  assert.equal(changes[0].enabled, true);
});

function modalSession() {
  const reads = [];
  const state = {};
  const refs = {
    baseline: { current: null },
    dirty: { current: false },
    current: { current: null },
    identityRef: { current: 'owner' },
    gameSelectionRef: { current: null },
    gameRequestRef: { current: null },
    confirmed: { current: { onSaved: () => undefined, onLoaded: () => undefined } },
    writes: { current: new Map() },
    createdOpening: { current: null },
    unansweredCreate: { current: null },
    saveUnanswered: { current: false }
  };
  const setters = Object.fromEntries(
    [
      'Config',
      'Loading',
      'Saving',
      'Error',
      'LoadError',
      'Missing',
      'DiscardConfirmOpen',
      'OverwriteEnabledConfirmOpen',
      'GameSelection',
      'LoadingGameSelectionService',
      'GameLoaded',
      'GameLoadError'
    ].map((name) => [
      'set' + name,
      (value) => {
        state[name] = typeof value === 'function' ? value(state[name]) : value;
      }
    ])
  );
  const bindings = {
    ...refs,
    ...setters,
    baseKey,
    t: (key) => key,
    isAbortError: (error) => error.name === 'AbortError',
    isUnansweredError,
    getErrorMessage: (error) => error.message,
    failedAttempt,
    failedWith,
    startOverRef: { current: () => undefined },
    isSamePrefillSchedule: (left, right) => JSON.stringify(left) === JSON.stringify(right),
    ApiService: {
      getScheduledPrefillConfig: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    }
  };
  return {
    state,
    refs,
    reads,
    bindings,
    open(target) {
      refs.current.current = target;
      return effect(configModalSource, 'const opening = target?.opening', {
        ...bindings,
        target
      })();
    }
  };
}
test('A to B to A late reads cannot replace the active draft or its loading state', async () => {
  const f = modalSession();
  const a = {
    opening: 1,
    serviceKey: 'steam',
    scheduleId: record().id,
    create: false,
    schedule: record()
  };
  const b = {
    ...a,
    opening: 2,
    scheduleId: record('00000000-0000-4000-8000-000000000002').id,
    schedule: record('00000000-0000-4000-8000-000000000002', { name: 'B' })
  };
  const closeA = f.open(a);
  closeA();
  const closeB = f.open(b);
  closeB();
  f.open({ ...a, opening: 3 });
  f.refs.dirty.current = true;
  f.state.Config = record(undefined, { name: 'Typed' });
  f.reads[1].reject(new Error('late'));
  f.reads[0].resolve(configuration([record(undefined, { name: 'Old' })]));
  await flush();
  assert.equal(f.state.Config.name, 'Typed');
  assert.equal(f.state.Error, null);
  assert.equal(f.state.Loading, true);
  f.reads[2].resolve(configuration([record(undefined, { name: 'Server' })]));
  await flush();
  await flush();
  assert.equal(f.state.Config.name, 'Typed');
  assert.equal(f.state.Loading, false);
});
test('missing exact ID never opens the first record and canceled reopen restores the confirmed seed', async () => {
  const f = modalSession();
  f.open({
    opening: 1,
    serviceKey: 'steam',
    scheduleId: '00000000-0000-4000-8000-000000000099',
    create: false,
    schedule: null
  });
  f.reads[0].resolve(configuration());
  await flush();
  assert.equal(f.state.Missing, true);
  assert.equal(f.state.Config, null);
  f.open({
    opening: 2,
    serviceKey: 'steam',
    scheduleId: record().id,
    create: true,
    schedule: record()
  });
  assert.equal(f.state.Config.name, 'Evening');
  assert.equal(f.state.Loading, false);
});

test('editor read failure survives edits and a pending same-record reopen until success', async () => {
  const f = modalSession();
  const first = {
    opening: 1,
    serviceKey: 'steam',
    scheduleId: record().id,
    create: false,
    schedule: record()
  };
  f.open(first);
  f.reads[0].reject(new Error('read failed'));
  await flush();
  assert.equal(
    f.state.LoadError.message,
    'management.schedules.services.scheduledPrefill.config.summaryError'
  );

  arrow(configModalSource, 'change', {
    baseline: f.refs.baseline,
    dirty: f.refs.dirty,
    saveUnanswered: f.refs.saveUnanswered,
    isSamePrefillSchedule: f.bindings.isSamePrefillSchedule,
    setConfig: f.bindings.setConfig,
    setError: f.bindings.setError
  })({ ...record(), name: 'Draft' });
  assert.equal(
    f.state.LoadError.message,
    'management.schedules.services.scheduledPrefill.config.summaryError'
  );

  const second = { ...first, opening: 2 };
  f.open(second);
  assert.equal(
    f.state.LoadError.message,
    'management.schedules.services.scheduledPrefill.config.summaryError'
  );
  f.reads[1].resolve(configuration());
  await flush();
  assert.equal(f.state.LoadError, null);
});
test('save confirms only its record and an old completion cannot close a later opening', async () => {
  const f = modalSession();
  const target = {
    opening: 1,
    serviceKey: 'steam',
    scheduleId: record().id,
    create: false,
    schedule: record()
  };
  f.refs.current.current = target;
  const write = deferred(),
    calls = [];
  f.refs.confirmed.current.onSaved = (...args) => calls.push(args);
  const commit = arrow(configModalSource, 'commitSave', {
    ...f.bindings,
    target,
    config: record(undefined, { name: 'Saved' }),
    saving: false,
    missing: false,
    getPersistentServiceId: () => 'Steam',
    onClose: () => calls.push('close'),
    saveRefused: async () => ({ status: 'saved', saved: await write.promise })
  });
  const saving = commit();
  f.refs.current.current = { ...target, opening: 2 };
  write.resolve(configuration([record(undefined, { name: 'Saved' })]));
  await saving;
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], 'steam');
  assert.equal(calls[0][1].name, 'Saved');
});
test('a conflicting record save retains the draft and keeps the editor open', async () => {
  const f = modalSession();
  const target = {
    opening: 1,
    serviceKey: 'steam',
    scheduleId: record().id,
    create: true,
    schedule: record()
  };
  f.refs.current.current = target;
  f.state.Config = target.schedule;
  let closed = false;
  await arrow(configModalSource, 'commitSave', {
    ...f.bindings,
    target,
    config: target.schedule,
    saving: false,
    missing: false,
    getPersistentServiceId: () => 'Steam',
    onClose: () => {
      closed = true;
    },
    ApiService: {
      createScheduledPrefillSchedule: async () => {
        throw new Error('name conflict');
      }
    }
  })();
  assert.equal(closed, false);
  assert.equal(f.state.Config, target.schedule);
  assert.equal(f.state.Saving, false);
  assert.ok(f.state.Error);
});
test('summary coalesces one read and one trailing pass and rejects a read started before a mutation', async () => {
  const reads = [],
    snapshots = [],
    request = { current: null },
    revision = { current: 0 };
  const refresh = arrow(detailSource, 'refreshSchedule', {
    request,
    revision,
    ApiService: {
      getScheduledPrefillSchedule: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    },
    setSchedule: (value) => snapshots.push(value),
    setLoading: () => undefined,
    setError: () => undefined,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message
  });
  const first = refresh();
  refresh();
  refresh();
  assert.equal(reads.length, 1);
  revision.current++;
  reads[0].resolve([{ name: 'Old' }]);
  await flush();
  assert.equal(reads.length, 2);
  assert.equal(snapshots.length, 0);
  reads[1].resolve([{ name: 'Confirmed' }]);
  await first;
  assert.deepEqual(snapshots, [[{ name: 'Confirmed' }]]);
});
test('every schedules event refreshes even when aggregate timing did not change', () => {
  const callbacks = new Map();
  let count = 0;
  effect(detailSource, "on('SchedulesUpdated'", {
    on: (key, callback) => callbacks.set(key, callback),
    off: () => undefined,
    refreshSchedule: () => {
      count++;
      return Promise.resolve();
    }
  })();
  callbacks.get('SchedulesUpdated')([]);
  callbacks.get('SchedulesUpdated')([]);
  assert.equal(count, 2);
});
test('partial settings save retains only the failed dirty field for retry', async () => {
  let dayWrites = 0,
    modeWrites = 0,
    closes = 0;
  const dirty = { current: { days: true, mode: true } },
    saved = { current: { days: 30, mode: 'keepAcrossRestart' } };
  const revisions = { current: { days: 0, mode: 0 } };
  let errors = {};
  const bindings = {
    saving: false,
    clearing: false,
    clearPending: false,
    session: { current: { opened: true, id: 1 } },
    days: 60,
    mode: 'fullPersistence',
    dirty,
    saved,
    revisions,
    daysWrite: { current: { serial: 0, pending: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    setSaving: () => undefined,
    setMode: () => undefined,
    setReadErrors: () => undefined,
    setSaveErrors: (update) => {
      errors = update(errors);
    },
    setPartlySaved: () => undefined,
    onClose: () => closes++,
    t: (_key, { error }) => error,
    baseKey,
    getChangeErrorMessage: (error) => error.message,
    isUnansweredError,
    failedAttempt,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {
      updatePersistentPrefillValidity: async () => {
        dayWrites++;
      },
      setScheduledPrefillPersistence: async () => {
        modeWrites++;
        if (modeWrites === 1) throw new Error('mode failed');
        return { persistenceMode: 'fullPersistence' };
      }
    }
  };
  await arrow(sharedSource, 'save', bindings)();
  assert.deepEqual(dirty.current, { days: false, mode: true });
  assert.equal(closes, 0);
  assert.equal(errors.mode.text, 'mode failed');
  await arrow(sharedSource, 'save', bindings)();
  assert.equal(dayWrites, 1);
  assert.equal(modeWrites, 2);
  assert.equal(closes, 1);
});
test('clearing stored logins waits for Save and runs before the other settings', async () => {
  const calls = [];
  let clearAnswer = [{ service: 'Steam', outcome: 'cleared' }];
  const state = { clearPending: true };
  const bindings = {
    saving: false,
    clearing: false,
    clearPending: true,
    session: { current: { opened: true, id: 1 } },
    days: 60,
    mode: null,
    dirty: { current: { days: true, mode: false } },
    saved: { current: { days: 30, mode: null } },
    revisions: { current: { days: 0, mode: 0 } },
    daysWrite: { current: { serial: 0, pending: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    t: (key) => key,
    baseKey,
    setSaving: () => undefined,
    setMode: () => undefined,
    setReadErrors: () => undefined,
    setSaveErrors: () => undefined,
    setPartlySaved: () => undefined,
    setClearing: (value) => calls.push(['clearing', value]),
    setClearOpen: (value) => calls.push(['confirm', value]),
    setClearPending: (value) => {
      state.clearPending = value;
    },
    setClearOutcome: (value) => {
      state.outcome = typeof value === 'function' ? value(state.outcome) : value;
    },
    setDiscardOpen: (value) => calls.push(['discard', value]),
    onClose: () => calls.push(['close']),
    serviceNames: (services) => services.join(', '),
    failedWith,
    containers: {
      clearLogins: async () => {
        calls.push(['clear']);
        return clearAnswer;
      },
      loadPersistentContainers: () => undefined
    },
    ApiService: {
      updatePersistentPrefillValidity: async () => calls.push(['days'])
    }
  };

  // Cancel or X with the choice on asks before discarding, and clears nothing.
  arrow(sharedSource, 'close', bindings)();
  assert.deepEqual(calls, [['discard', true]]);

  calls.length = 0;
  await arrow(sharedSource, 'save', bindings)();
  assert.deepEqual(calls, [
    ['clearing', true],
    ['clear'],
    ['clearing', false],
    ['confirm', false],
    ['days'],
    ['close']
  ]);
  assert.equal(state.clearPending, false);

  // A partial failure keeps the choice on and the dialog open so Save can retry it.
  calls.length = 0;
  state.clearPending = true;
  clearAnswer = [
    { service: 'Steam', outcome: 'cleared' },
    { service: 'Epic', outcome: 'failed' }
  ];
  bindings.dirty.current.days = false;
  await arrow(sharedSource, 'save', bindings)();
  assert.equal(state.clearPending, true);
  assert.equal(state.outcome.failed, true);
  assert.equal(
    calls.some(([name]) => name === 'close'),
    false
  );
});
test('unread shared settings never write the other field', async () => {
  let writes = 0;
  await arrow(sharedSource, 'save', {
    saving: false,
    clearing: false,
    clearPending: false,
    session: { current: { opened: true, id: 1 } },
    days: 60,
    mode: null,
    dirty: { current: { days: false, mode: true } },
    saved: { current: { days: 60, mode: null } },
    revisions: { current: { days: 0, mode: 0 } },
    setSaving: () => undefined,
    setMode: () => undefined,
    setReadErrors: () => undefined,
    setSaveErrors: () => undefined,
    setPartlySaved: () => undefined,
    onClose: () => undefined,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {
      setScheduledPrefillPersistence: async () => {
        writes++;
      }
    }
  })();
  assert.equal(writes, 0);
});
const activityRun = (runId, state, patch = {}) => ({
  runId,
  scheduleName: 'Evening',
  recovering: false,
  cancelRequested: false,
  completedAtUtc: null,
  historyIncomplete: false,
  options: { selection: 'All', operatingSystems: [] },
  ...patch,
  snapshot: {
    state,
    reason: null,
    startedAt: '2026-09-24T10:00:00Z',
    totalApps: 3,
    completedApps: 1,
    cachedApps: 0,
    failedApps: 0,
    bytesTransferred: 0,
    ...patch.snapshot
  }
});
const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const activityBindings = {
  baseKey,
  VARIANT_BY_STATUS,
  useTranslation: primitives.useTranslation,
  useConnectionLost: () => false,
  useReaderClock: () => ({}),
  Modal: 'Modal',
  Button: 'Button',
  Alert: 'Alert',
  Badge: 'Badge',
  ErrorBlock: 'ErrorBlock',
  EnhancedDropdown: 'EnhancedDropdown',
  ProgressBar: 'ProgressBar',
  LoadingSpinner: 'LoadingSpinner',
  StatusDot: 'StatusDot',
  FormattedTimestamp: 'FormattedTimestamp',
  CollapsibleRegion: 'CollapsibleRegion',
  ChevronDown: 'ChevronDown',
  CustomScrollbar: 'Scrollbar',
  SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
  SCHEDULED_PREFILL_PLATFORM_UI: Object.fromEntries(
    order.map((key) => [key, { icon: 'ServiceIcon', rowClassName: key }])
  ),
  supportsConcurrentPrefill: (container) => container.maxConcurrentRuns > 1,
  isPrefillRunActive: (run) => run.snapshot.state === 'running',
  getPrefillRunProgress: () => ({
    state: 'downloading',
    percentComplete: 10,
    bytesPerSecond: 0,
    totalBytes: 0,
    bytesDownloaded: 0,
    currentAppId: null
  }),
  getPrefillProgressStateKey: (state) => `state.${state}`,
  getPrefillRunReasonKey: (reason) => (reason ? `reason.${reason}` : null),
  prefillRunKey: (run) => `key:${run.runId}`,
  shownGameName,
  formatTimestamp: (value) => value,
  formatDurationFromSeconds: (seconds) => `${seconds}s`,
  formatEtaShort: (seconds) => `${seconds}s`,
  formatBytes: (bytes) => `${bytes} B`,
  formatCount: (count) => String(count),
  formatSpeed: (speed) => `${speed} B/s`,
  getPersistentServiceId: (serviceKey) => serviceKey,
  ScheduledPrefillRecentRun: 'RecentRun'
};

test('Activity lists running and recent runs across services and cancels the exact run', () => {
  const calls = [];
  const render = component(activitySource, 'ScheduledPrefillActivityModal', {
    ...activityBindings,
    useState: (initial) => [initial, () => undefined]
  });
  const containers = (patch) => ({
    persistentContainers: [],
    persistentError: null,
    containersByServiceKey: new Map([
      [
        'steam',
        {
          maxConcurrentRuns: 2,
          runs: [
            activityRun('steam-done', 'completed', {
              snapshot: { startedAt: '2026-09-24T08:00:00Z' }
            }),
            activityRun('steam-live', 'running')
          ]
        }
      ],
      [
        'xbox',
        {
          maxConcurrentRuns: 2,
          runs: [
            activityRun('xbox-live', 'running'),
            activityRun('xbox-failed', 'failed', {
              snapshot: { startedAt: '2026-09-24T09:00:00Z', failedApps: 1 }
            })
          ]
        }
      ]
    ]),
    cancelingRunIds: [],
    runErrors: {},
    loadPersistentContainers: async () => undefined,
    handleCancelPersistentDownload: (...args) => calls.push(args),
    ...patch
  });
  const tree = render({
    opened: true,
    disabled: false,
    onClose: () => undefined,
    containers: containers({ persistentError: { text: 'refresh failed', attempt: 1 } })
  });
  assert.equal(walk(tree, 'Alert').length, 1);
  assert.equal(
    walk(tree, 'Alert')[0].props.key,
    1,
    'the refresh failure alert is not keyed on its attempt, so a repeat is not read out'
  );
  assert.equal(walk(tree, 'ErrorBlock').length, 0);
  // Recent runs come newest first across services, one line each, keyed by run.
  assert.deepEqual(
    walk(tree, 'RecentRun').map((node) => [node.props.key, node.props.serviceKey]),
    [
      ['key:xbox-failed', 'xbox'],
      ['key:steam-done', 'steam']
    ]
  );
  const cancel = walk(tree, 'Button').filter((node) => textOf(node) === 'common.cancel');
  assert.equal(cancel.length, 2);
  cancel[0].props.onClick();
  cancel[1].props.onClick();
  assert.deepEqual(calls, [
    ['steam', 'steam-live'],
    ['xbox', 'xbox-live']
  ]);
  assert.equal(walk(tree, 'section').length, 2);

  const unread = render({
    opened: true,
    disabled: false,
    onClose: () => undefined,
    containers: containers({
      persistentContainers: null,
      persistentError: { text: 'refresh failed', attempt: 1 }
    })
  });
  assert.equal(walk(unread, 'ErrorBlock').length, 1);
  assert.equal(walk(unread, 'RecentRun').length, 0);
});

test('game selection stays local and retains IDs absent from the current library', async () => {
  const picker = findSoleNode(
    configModalSource,
    'picker',
    (node) =>
      ts.isJsxSelfClosingElement(node) &&
      node.tagName.getText(configModalSource) === 'GameSelectionModal'
  );
  const save = picker.attributes.properties.find(
    (node) => ts.isJsxAttribute(node) && node.name.text === 'onSave'
  );
  assert.ok(save?.initializer?.expression);
  let changed;
  const config = record();
  const callback = bindLifted(save.initializer.expression.getText(configModalSource), {
    config,
    target: { scheduleId: config.id },
    gameSelection: {
      scheduleId: config.id,
      games: [
        { appId: '10', name: 'Known' },
        { appId: '20', name: 'New' }
      ]
    },
    change: (value) => {
      changed = value;
    }
  });
  await callback(['20']);
  assert.deepEqual(changed.selectedAppIds, ['not-in-library', '20']);
  assert.deepEqual(config.selectedAppIds, ['10', 'not-in-library']);
});

test('selection opening refuses account login gaps without side effects and keeps anonymous services ready', () => {
  const openSelection = (serviceKey, gameSelectionBlocked) => {
    const changes = [];
    const gameSelectionRef = { current: null };
    arrow(configModalSource, 'handleOpenGameSelection', {
      target: {
        opening: 1,
        serviceKey,
        scheduleId: record().id,
        create: false,
        schedule: record()
      },
      config: record(),
      saving: false,
      gameSelectionBlocked,
      container: {
        sessionId: 'session',
        isRunning: gameSelectionBlocked !== 'container',
        isAuthenticated: gameSelectionBlocked === null,
        needsRelogin: false
      },
      baseKey,
      t: (key) => key,
      isScheduledPrefillAnonymousService: (key) => ['battleNet', 'riot'].includes(key),
      setError: (value) => changes.push(['error', value]),
      setGameLoadError: (value) => changes.push(['loadError', value]),
      setGameLoaded: (value) => changes.push(['loaded', value]),
      gameRequestRef: { current: null },
      gameSelectionRef,
      setGameSelection: (value) => changes.push(['selection', value]),
      loadGameSelection: (...args) => changes.push(['load', ...args])
    })();
    return { changes, gameSelectionRef };
  };

  for (const serviceKey of ['steam', 'epic', 'xbox']) {
    const blocked = openSelection(serviceKey, 'login');
    assert.deepEqual(blocked.changes, []);
    assert.equal(blocked.gameSelectionRef.current, null);
  }
  for (const serviceKey of order) {
    const stopped = openSelection(serviceKey, 'container');
    assert.deepEqual(stopped.changes, [], serviceKey);
    assert.equal(stopped.gameSelectionRef.current, null);
  }
  for (const serviceKey of ['battleNet', 'riot']) {
    const ready = openSelection(serviceKey, null);
    assert.equal(ready.gameSelectionRef.current.serviceKey, serviceKey);
    assert.deepEqual(ready.changes.at(-1), ['load', serviceKey, 'session']);
  }
});
test('shared reads succeed independently and cannot overwrite a dirty field', async () => {
  const reads = { days: deferred(), mode: deferred() },
    state = {};
  const setters = Object.fromEntries(
    [
      'Days',
      'Mode',
      'ReadErrors',
      'SaveErrors',
      'Saving',
      'Clearing',
      'ClearPending',
      'ClearOpen',
      'DiscardOpen',
      'ClearOutcome',
      'Overrides'
    ].map((name) => [
      'set' + name,
      (value) => {
        state[name] = typeof value === 'function' ? value(state[name]) : value;
      }
    ])
  );
  const dirty = { current: { days: false, mode: false } };
  const revisions = { current: { days: 0, mode: 0 } };
  effect(sharedSource, 'ApiService.getPersistentPrefillValidity', {
    ...setters,
    opened: true,
    session: { current: { id: 1, opened: true } },
    dirty,
    revisions,
    daysWrite: { current: { serial: 0, pending: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    saved: { current: { days: 30, mode: null } },
    t: (key) => key,
    baseKey,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    ApiService: {
      getPersistentPrefillValidity: () => reads.days.promise,
      getScheduledPrefillConfig: () => reads.mode.promise
    }
  })();
  state.Days = 60;
  dirty.current.days = true;
  revisions.current.days += 1;
  reads.days.resolve({ days: 90 });
  reads.mode.resolve(configuration());
  await flush();
  assert.equal(state.Days, 60);
  assert.equal(state.Mode, 'keepAcrossRestart');
});
test('shared successful writes cannot be replaced by their delayed opening reads', async () => {
  const reads = { days: deferred(), mode: deferred() };
  const state = {};
  const dirty = { current: { days: false, mode: false } };
  const saved = { current: { days: 30, mode: 'keepAcrossRestart' } };
  const revisions = { current: { days: 0, mode: 0 } };
  const session = { current: { id: 1, opened: true } };
  const set = (name) => (value) => {
    state[name] = typeof value === 'function' ? value(state[name]) : value;
  };
  const common = {
    opened: true,
    session,
    dirty,
    revisions,
    saved,
    daysWrite: { current: { serial: 0, pending: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    setDays: set('Days'),
    setMode: set('Mode'),
    setReadErrors: set('ReadErrors'),
    setSaveErrors: set('SaveErrors'),
    setPartlySaved: set('PartlySaved'),
    setSaving: set('Saving'),
    setClearing: set('Clearing'),
    setClearPending: set('ClearPending'),
    setClearOpen: set('ClearOpen'),
    setDiscardOpen: set('DiscardOpen'),
    setClearOutcome: set('ClearOutcome'),
    setOverrides: set('Overrides'),
    t: (key) => key,
    baseKey,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    onClose: () => undefined,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {
      getPersistentPrefillValidity: () => reads.days.promise,
      getScheduledPrefillConfig: () => reads.mode.promise,
      updatePersistentPrefillValidity: async () => undefined,
      setScheduledPrefillPersistence: async () => ({ persistenceMode: 'fullPersistence' })
    }
  };
  effect(sharedSource, 'ApiService.getPersistentPrefillValidity', common)();
  revisions.current.days += 1;
  revisions.current.mode += 1;
  dirty.current = { days: true, mode: true };
  state.Days = 60;
  state.Mode = 'fullPersistence';

  await arrow(sharedSource, 'save', {
    ...common,
    saving: false,
    clearing: false,
    clearPending: false,
    days: 60,
    mode: 'fullPersistence'
  })();
  assert.deepEqual(saved.current, { days: 60, mode: 'fullPersistence' });
  assert.deepEqual(dirty.current, { days: false, mode: false });

  reads.days.resolve({ days: 90 });
  reads.mode.resolve(configuration());
  await flush();
  assert.deepEqual(saved.current, { days: 60, mode: 'fullPersistence' });
  assert.equal(state.Days, 60);
  assert.equal(state.Mode, 'fullPersistence');
});
test('a closed settings save reloads containers and reports a failure on the page', async () => {
  const run = async (finish, savedDays, notices) => {
    const session = { current: { opened: true, id: 1 } };
    const saved = { current: { days: 30, mode: 'keepAcrossRestart' } };
    const pending = deferred();
    const seen = [];
    let reloads = 0;
    let dialogErrors = {};
    const bindings = {
      saving: false,
      clearing: false,
      clearPending: false,
      session,
      days: 60,
      mode: 'keepAcrossRestart',
      dirty: { current: { days: true, mode: false } },
      saved,
      revisions: { current: { days: 1, mode: 1 } },
      daysWrite: { current: { serial: 0, pending: 0 } },
      modeWrite: { current: { serial: 0, pending: 0 } },
      setSaving: () => undefined,
      setClearing: () => undefined,
      setClearOpen: () => undefined,
      setClearPending: () => undefined,
      setClearOutcome: () => undefined,
      setMode: () => undefined,
      setDays: () => undefined,
      setReadErrors: () => undefined,
      setSaveErrors: (update) => {
        dialogErrors = update(dialogErrors);
      },
      getChangeErrorMessage: (error) => error.message,
      isUnansweredError,
      t: (key, values) => (values && values.error ? `${key}:${values.error}` : key),
      baseKey,
      notifyError: (message) => seen.push(message),
      onClose: () => {
        session.current = { opened: false, id: session.current.id + 1 };
      },
      containers: {
        loadPersistentContainers: () => {
          reloads += 1;
        }
      },
      ApiService: {
        updatePersistentPrefillValidity: () => pending.promise
      }
    };
    const saving = arrow(sharedSource, 'save', bindings)();
    arrow(sharedSource, 'close', { ...bindings, saving: true })();
    finish(pending);
    await saving;
    assert.deepEqual(
      { reloads, notices: seen, dialogErrors, savedDays: saved.current.days },
      { reloads: 1, notices, dialogErrors: {}, savedDays }
    );
  };
  await run((pending) => pending.reject(new Error('validity write failed')), 30, [
    `${baseKey}.settings.saveError:validity write failed`
  ]);
  await run((pending) => pending.resolve(), 60, []);
});
test('a validity read that started before the write stored does not present the previous days', async () => {
  const put = deferred();
  const state = {};
  const dirty = { current: { days: false, mode: false } };
  const saved = { current: { days: 30, mode: 'keepAcrossRestart' } };
  const revisions = { current: { days: 0, mode: 0 } };
  const daysWrite = { current: { serial: 0, pending: 0 } };
  const modeWrite = { current: { serial: 0, pending: 0 } };
  const session = { current: { id: 1, opened: true } };
  const set = (name) => (value) => {
    state[name] = typeof value === 'function' ? value(state[name]) : value;
  };
  const common = {
    opened: true,
    session,
    dirty,
    revisions,
    saved,
    daysWrite,
    modeWrite,
    setDays: set('Days'),
    setMode: set('Mode'),
    setReadErrors: set('ReadErrors'),
    setSaveErrors: set('SaveErrors'),
    setPartlySaved: set('PartlySaved'),
    setSaving: set('Saving'),
    setClearing: set('Clearing'),
    setClearPending: set('ClearPending'),
    setClearOpen: set('ClearOpen'),
    setDiscardOpen: set('DiscardOpen'),
    setClearOutcome: set('ClearOutcome'),
    setOverrides: set('Overrides'),
    t: (key) => key,
    baseKey,
    notifyError: () => undefined,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    onClose: () => undefined,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {}
  };
  const open = (reads) =>
    effect(sharedSource, 'ApiService.getPersistentPrefillValidity', {
      ...common,
      ApiService: {
        getPersistentPrefillValidity: () => reads.days.promise,
        getScheduledPrefillConfig: () => reads.mode.promise
      }
    })();
  const first = { days: deferred(), mode: deferred() };
  const stopFirst = open(first);
  first.days.resolve({ days: 30 });
  first.mode.resolve(configuration());
  await flush();
  stopFirst();
  state.Days = 60;
  state.Saving = true;
  dirty.current.days = true;
  let save;
  try {
    save = arrow(sharedSource, 'save', {
      ...common,
      saving: false,
      clearing: false,
      clearPending: false,
      days: 60,
      mode: 'keepAcrossRestart',
      ApiService: { updatePersistentPrefillValidity: () => put.promise }
    })();
    await flush();
    arrow(sharedSource, 'close', {
      ...common,
      clearing: false,
      saving: true,
      onClose: () => {
        session.current = { opened: false, id: session.current.id + 1 };
      }
    })();
    session.current = { opened: true, id: session.current.id + 1 };
    const reopen = { days: deferred(), mode: deferred() };
    open(reopen);
    reopen.days.resolve({ days: 14 });
    reopen.mode.resolve(configuration());
    await flush();
    assert.deepEqual(
      {
        days: state.Days,
        saving: state.Saving,
        savedDays: saved.current.days,
        dirty: dirty.current.days
      },
      { days: 60, saving: true, savedDays: 30, dirty: true }
    );
    put.resolve();
    await save;
    assert.deepEqual(
      {
        days: state.Days,
        saving: state.Saving,
        savedDays: saved.current.days,
        dirty: dirty.current.days
      },
      { days: 60, saving: false, savedDays: 60, dirty: false }
    );
  } finally {
    put.resolve();
    if (save) await save;
  }
});
test('a persistence read that started before the write stored does not present the previous mode', async () => {
  const put = deferred();
  const state = {};
  const dirty = { current: { days: false, mode: false } };
  const saved = { current: { days: 30, mode: 'keepAcrossRestart' } };
  const revisions = { current: { days: 0, mode: 0 } };
  const daysWrite = { current: { serial: 0, pending: 0 } };
  const modeWrite = { current: { serial: 0, pending: 0 } };
  const session = { current: { id: 1, opened: true } };
  const set = (name) => (value) => {
    state[name] = typeof value === 'function' ? value(state[name]) : value;
  };
  const common = {
    opened: true,
    session,
    dirty,
    revisions,
    saved,
    daysWrite,
    modeWrite,
    setDays: set('Days'),
    setMode: set('Mode'),
    setReadErrors: set('ReadErrors'),
    setSaveErrors: set('SaveErrors'),
    setPartlySaved: set('PartlySaved'),
    setSaving: set('Saving'),
    setClearing: set('Clearing'),
    setClearPending: set('ClearPending'),
    setClearOpen: set('ClearOpen'),
    setDiscardOpen: set('DiscardOpen'),
    setClearOutcome: set('ClearOutcome'),
    setOverrides: set('Overrides'),
    t: (key) => key,
    baseKey,
    notifyError: () => undefined,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    onClose: () => undefined,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {}
  };
  const open = (reads) =>
    effect(sharedSource, 'ApiService.getPersistentPrefillValidity', {
      ...common,
      ApiService: {
        getPersistentPrefillValidity: () => reads.days.promise,
        getScheduledPrefillConfig: () => reads.mode.promise
      }
    })();
  const first = { days: deferred(), mode: deferred() };
  const stopFirst = open(first);
  first.days.resolve({ days: 30 });
  first.mode.resolve(configuration());
  await flush();
  stopFirst();
  state.Mode = 'fullPersistence';
  state.Saving = true;
  dirty.current.mode = true;
  let save;
  try {
    save = arrow(sharedSource, 'save', {
      ...common,
      saving: false,
      clearing: false,
      clearPending: false,
      days: 30,
      mode: 'fullPersistence',
      ApiService: {
        setScheduledPrefillPersistence: () => put.promise
      }
    })();
    await flush();
    arrow(sharedSource, 'close', {
      ...common,
      clearing: false,
      saving: true,
      onClose: () => {
        session.current = { opened: false, id: session.current.id + 1 };
      }
    })();
    session.current = { opened: true, id: session.current.id + 1 };
    const reopen = { days: deferred(), mode: deferred() };
    const stale = configuration();
    stale.persistenceMode = 'killOnRestart';
    stale.steam.persistenceMode = 'fullPersistence';
    open(reopen);
    reopen.days.resolve({ days: 30 });
    reopen.mode.resolve(stale);
    await flush();
    assert.deepEqual(
      {
        mode: state.Mode,
        saving: state.Saving,
        savedMode: saved.current.mode,
        dirty: dirty.current.mode,
        overrides: state.Overrides
      },
      {
        mode: 'fullPersistence',
        saving: true,
        savedMode: 'keepAcrossRestart',
        dirty: true,
        overrides: [`${baseKey}.services.steam`]
      }
    );
    put.resolve({ persistenceMode: 'fullPersistence' });
    await save;
    assert.deepEqual(
      {
        mode: state.Mode,
        saving: state.Saving,
        savedMode: saved.current.mode,
        dirty: dirty.current.mode
      },
      { mode: 'fullPersistence', saving: false, savedMode: 'fullPersistence', dirty: false }
    );
  } finally {
    put.resolve({ persistenceMode: 'fullPersistence' });
    if (save) await save;
  }
});
test('summary failure retains its populated rows and drains a pending refresh', async () => {
  const reads = [],
    snapshots = [[{ name: 'Existing' }]];
  const refresh = arrow(detailSource, 'refreshSchedule', {
    request: { current: null },
    revision: { current: 0 },
    ApiService: {
      getScheduledPrefillSchedule: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    },
    setSchedule: (value) => snapshots.push(value),
    setLoading: () => undefined,
    setError: () => undefined,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message
  });
  const pending = refresh();
  refresh();
  reads[0].reject(new Error('offline'));
  await flush();
  assert.equal(reads.length, 2);
  assert.deepEqual(snapshots, [[{ name: 'Existing' }]]);
  reads[1].resolve([{ name: 'New' }]);
  await pending;
  assert.deepEqual(snapshots[1], [{ name: 'New' }]);
});

test('bulk confirmation changes only returned record enablement and preserves newer rows', async () => {
  const first = record(undefined, { enabled: false });
  const second = record('00000000-0000-4000-8000-000000000002', { enabled: false });
  let rows = [first, second].map((item) => ({ ...item, serviceId: 'Steam', scheduleId: item.id }));
  const records = { current: new Map([['steam:' + first.id, first]]) };
  const calls = [];
  await arrow(detailSource, 'bulk', {
    pending: { current: new Set() },
    disabled: false,
    setPendingKeys: () => undefined,
    ApiService: {
      setScheduledPrefillSchedulesEnabled: async (...args) => {
        calls.push(args);
        return configuration([record()]);
      }
    },
    revision: { current: 0 },
    records,
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY: { Steam: 'steam' },
    setSchedule: (update) => {
      rows = update(rows);
    },
    setConfig: () => undefined,
    refreshSchedule: () => undefined,
    setError: assert.fail,
    getErrorMessage: (error) => error.message
  })(true);
  assert.deepEqual(
    rows.map((row) => row.enabled),
    [true, false]
  );
  assert.equal(records.current.get('steam:' + first.id).enabled, true);
  assert.deepEqual(calls, [[true]]);
  assert.deepEqual(rows[1], { ...second, serviceId: 'Steam', scheduleId: second.id });
});

class ModalNode {
  constructor(document, name) {
    this.document = document;
    this.name = name;
    this.connected = true;
    this.parent = null;
    this.children = [];
    this.focusables = [];
    this.focusCalls = 0;
  }

  append(child) {
    child.parent = this;
    this.children.push(child);
    child.setConnected(this.connected);
  }

  contains(target) {
    for (let node = target; node; node = node.parent) if (node === this) return true;
    return false;
  }

  focus() {
    this.focusCalls++;
    this.document.activeElement = this;
  }

  setConnected(connected) {
    this.connected = connected;
    for (const child of this.children) child.setConnected(connected);
  }
}

function createModalDocument(activeElement) {
  const root = {
    setAttribute: () => undefined,
    removeAttribute: () => undefined
  };
  return {
    activeElement,
    body: {},
    documentElement: {
      clientWidth: 1440,
      classList: { add: () => undefined, remove: () => undefined }
    },
    getElementById: () => root,
    contains: (node) => node.connected
  };
}

function createModalHarness(document, onClose = () => undefined) {
  const runtime = hooks();
  const refs = [];
  const timers = new Map();
  const contentNode = new ModalNode(document, 'dialog');
  let timerId = 0;
  let tree = null;
  const React = {
    ...runtime,
    useRef(initial) {
      const ref = runtime.useRef(initial);
      if (!refs.includes(ref)) refs.push(ref);
      return ref;
    }
  };
  const render = component(modalSource, 'Modal', {
    React,
    useTranslation: () => ({ t: (key) => key }),
    createPortal: (node) => node,
    X: 'X',
    CustomScrollbar: 'CustomScrollbar',
    getFocusable: (node) => node.focusables,
    useDialogFocus: () => undefined,
    MODAL_EXIT_MS,
    document,
    Node: ModalNode,
    modalStack: [],
    modalIdCounter: 0,
    MODAL_BASE_Z: 80,
    MODAL_ELEVATED_BASE_Z: 10080,
    modalTopZ: 80,
    elevatedTopZ: 10080,
    // The shipped root hold, reading this harness's document, with its counts starting at zero.
    holdAppRoot: bindLifted(liftConstArrow('src/utils/appRoot.ts', 'holdAppRoot'), {
      document,
      hiddenHolds: 0,
      inertHolds: 0
    }),
    holdScrollLock: bindLifted(liftConstArrow('src/utils/appRoot.ts', 'holdScrollLock'), {
      document,
      window: { innerWidth: 1440 },
      scrollHolds: 0
    }),
    setTimeout: (callback, delay) => {
      const id = ++timerId;
      timers.set(id, { callback, delay });
      return id;
    },
    clearTimeout: (id) => timers.delete(id)
  });
  const commit = (nextTree) => {
    const previousDialog = walk(tree, 'div').find((node) => node.props.role === 'dialog');
    const nextDialog = walk(nextTree, 'div').find((node) => node.props.role === 'dialog');
    if (previousDialog && !nextDialog) {
      previousDialog.props.ref.current = null;
      contentNode.setConnected(false);
    }
    if (nextDialog) {
      contentNode.setConnected(true);
      nextDialog.props.ref.current = contentNode;
    }
    tree = nextTree;
  };
  return {
    contentNode,
    draw(opened, flushPending = true) {
      return runtime.render(
        render,
        { opened, onClose, children: 'dialog body' },
        commit,
        flushPending
      );
    },
    open() {
      this.draw(true);
      return this.draw(true);
    },
    run(delay) {
      for (const [id, timer] of [...timers]) {
        if (timer.delay !== delay) continue;
        timers.delete(id);
        timer.callback();
      }
    },
    flushEffects: () => runtime.flushEffects(),
    previousFocus: () => refs[4],
    pendingTimers: (delay) => [...timers.values()].filter((timer) => timer.delay === delay).length,
    get tree() {
      return tree;
    }
  };
}

test('shared Modal backdrop closes only for direct outer and centering-surface clicks', () => {
  const pageTrigger = new ModalNode(null, 'page trigger');
  const document = createModalDocument(pageTrigger);
  pageTrigger.document = document;
  let closes = 0;
  const modal = createModalHarness(document, () => closes++);
  const tree = modal.open();
  const outer = walk(tree, 'div').find((node) => node.props.className.includes('modal-backdrop'));
  const center = outer.children[0];
  const card = walk(tree, 'div').find((node) => node.props.role === 'dialog');
  const nestedTarget = new ModalNode(document, 'nested dialog');

  outer.props.onClick({ target: outer, currentTarget: outer });
  assert.equal(closes, 1, 'outer padding closes once');

  center.props.onClick({ target: center, currentTarget: center });
  outer.props.onClick({ target: center, currentTarget: outer });
  assert.equal(closes, 2, 'centering gutter and its bubbled outer event close once');

  center.props.onClick({ target: card, currentTarget: center });
  outer.props.onClick({ target: card, currentTarget: outer });
  assert.equal(closes, 2, 'dialog descendants stay open');

  center.props.onClick({ target: nestedTarget, currentTarget: center });
  outer.props.onClick({ target: nestedTarget, currentTarget: outer });
  assert.equal(closes, 2, 'nested portal clicks do not close an ancestor');
});

test('shared Modal restores focus after committed removal and rejects detached openers', () => {
  for (const connected of [true, false]) {
    const trigger = new ModalNode(null, connected ? 'connected trigger' : 'detached trigger');
    const document = createModalDocument(trigger);
    trigger.document = document;
    const modal = createModalHarness(document);
    modal.open();
    assert.equal(document.activeElement, modal.contentNode, 'opening retains entrance focus');

    modal.draw(false);
    modal.run(250);
    assert.ok(modal.tree, 'the timer requests hiding before the committed removal');
    assert.equal(trigger.focusCalls, 0, 'the timer does not restore focus before removal');
    trigger.setConnected(connected);
    modal.draw(false);

    assert.equal(trigger.focusCalls, connected ? 1 : 0);
    assert.equal(modal.previousFocus().current, null, 'the stored opener clears after close');
  }
});

test('nested Modal focus restoration ends on the page trigger for every close ordering', () => {
  for (const order of ['batched', 'confirmation-first', 'editor-first']) {
    const pageTrigger = new ModalNode(null, 'Actions');
    const document = createModalDocument(pageTrigger);
    pageTrigger.document = document;
    const editor = createModalHarness(document);
    editor.open();
    const editorTrigger = new ModalNode(document, 'Cancel');
    editor.contentNode.append(editorTrigger);
    document.activeElement = editorTrigger;
    const confirmation = createModalHarness(document);
    confirmation.open();

    editor.draw(false);
    confirmation.draw(false);
    if (order === 'batched') {
      editor.run(250);
      confirmation.run(250);
      editor.draw(false, false);
      confirmation.draw(false, false);
      editor.flushEffects();
      confirmation.flushEffects();
    } else if (order === 'confirmation-first') {
      confirmation.run(250);
      confirmation.draw(false);
      assert.equal(document.activeElement, editorTrigger);
      editor.run(250);
      editor.draw(false);
    } else {
      editor.run(250);
      editor.draw(false);
      confirmation.run(250);
      confirmation.draw(false);
    }

    assert.equal(document.activeElement, pageTrigger, order);
    assert.equal(pageTrigger.focusCalls, 1, order);
    assert.equal(editorTrigger.focusCalls, order === 'confirmation-first' ? 1 : 0, order);
  }
});

test('nested Modal owns Escape and Tab and restores its editor trigger on close', () => {
  const pageTrigger = new ModalNode(null, 'Actions');
  const document = createModalDocument(pageTrigger);
  pageTrigger.document = document;
  let editorCloses = 0;
  let confirmationCloses = 0;
  const editor = createModalHarness(document, () => editorCloses++);
  editor.open();
  const editorTrigger = new ModalNode(document, 'Cancel');
  editor.contentNode.append(editorTrigger);
  document.activeElement = editorTrigger;
  const confirmation = createModalHarness(document, () => confirmationCloses++);
  const confirmationTree = confirmation.open();
  const confirmationOuter = walk(confirmationTree, 'div').find((node) =>
    node.props.className.includes('modal-backdrop')
  );
  const editorOuter = walk(editor.tree, 'div').find((node) =>
    node.props.className.includes('modal-backdrop')
  );
  let stopped = 0;
  const escape = {
    key: 'Escape',
    target: confirmation.contentNode,
    stopPropagation: () => stopped++
  };
  confirmationOuter.props.onKeyDown(escape);
  editorOuter.props.onKeyDown(escape);
  assert.equal(stopped, 1);
  assert.equal(confirmationCloses, 1);
  assert.equal(editorCloses, 0);

  const first = new ModalNode(document, 'first');
  const last = new ModalNode(document, 'last');
  confirmation.contentNode.append(first);
  confirmation.contentNode.append(last);
  confirmation.contentNode.focusables = [first, last];
  document.activeElement = first;
  let prevented = 0;
  const reverseTab = {
    key: 'Tab',
    shiftKey: true,
    target: first,
    preventDefault: () => prevented++,
    stopPropagation: () => undefined
  };
  confirmationOuter.props.onKeyDown(reverseTab);
  editorOuter.props.onKeyDown(reverseTab);
  assert.equal(document.activeElement, last);
  const forwardTab = {
    ...reverseTab,
    shiftKey: false,
    target: last
  };
  confirmationOuter.props.onKeyDown(forwardTab);
  editorOuter.props.onKeyDown(forwardTab);
  assert.equal(document.activeElement, first);
  assert.equal(prevented, 2);

  confirmation.draw(false);
  confirmation.run(250);
  confirmation.draw(false);
  assert.equal(document.activeElement, editorTrigger);
  assert.ok(walk(editor.tree, 'div').some((node) => node.props.role === 'dialog'));
});

test('stable Select Games wrapper restores focus across picker and confirmation dialogs', () => {
  const pageTrigger = new ModalNode(null, 'Actions');
  const document = createModalDocument(pageTrigger);
  pageTrigger.document = document;
  const editor = createModalHarness(document);
  editor.open();

  const selectGamesRef = { current: null };
  const opened = [];
  const section = component(platformSectionSource, 'ScheduledPrefillPlatformSection', {
    useTranslation: primitives.useTranslation,
    useRef: () => selectGamesRef,
    Button: 'Button',
    Badge: 'Badge',
    Tooltip: 'Tooltip',
    ScheduledPrefillGameFields: 'GameFields',
    ScheduledPrefillDownloadFields: 'DownloadFields',
    ScheduledPrefillNotificationFields: 'NotificationFields',
    ScheduledPrefillScheduleFields: 'ScheduleFields'
  });
  const sectionTree = section({
    serviceKey: 'steam',
    config: record(),
    gameSelectionLoading: false,
    gameSelectionBlocked: null,
    onChange: () => undefined,
    onSelectGames: () => opened.push(true),
    onClearGames: () => undefined
  });
  const stableTrigger = walk(sectionTree, 'span').find((node) =>
    node.props.className?.includes('scheduled-prefill-record-games__select-trigger')
  );
  const triggerNode = new ModalNode(document, 'Select games');
  const focusOptions = [];
  triggerNode.focus = (options) => {
    triggerNode.focusCalls++;
    focusOptions.push(options);
    document.activeElement = triggerNode;
  };
  editor.contentNode.append(triggerNode);
  stableTrigger.props.ref.current = triggerNode;
  assert.equal(stableTrigger.props.tabIndex, -1);
  walk(sectionTree, 'Button')[0].props.onClick();
  assert.deepEqual(opened, [true]);
  assert.deepEqual(focusOptions, [{ preventScroll: true }]);

  const picker = createModalHarness(document);
  picker.open();
  const pickerTrigger = new ModalNode(document, 'Cancel');
  picker.contentNode.append(pickerTrigger);
  document.activeElement = pickerTrigger;
  let confirmationCloses = 0;
  const confirmation = createModalHarness(document, () => confirmationCloses++);
  const confirmationTree = confirmation.open();
  const confirmationOuter = walk(confirmationTree, 'div').find((node) =>
    node.props.className.includes('modal-backdrop')
  );
  let stopped = 0;
  confirmationOuter.props.onKeyDown({
    key: 'Escape',
    target: confirmation.contentNode,
    stopPropagation: () => stopped++
  });
  assert.equal(stopped, 1);
  assert.equal(confirmationCloses, 1);
  confirmation.draw(false);
  confirmation.run(250);
  confirmation.draw(false);
  assert.equal(document.activeElement, pickerTrigger);
  assert.ok(walk(picker.tree, 'div').some((node) => node.props.role === 'dialog'));

  picker.draw(false);
  picker.run(250);
  picker.draw(false);
  assert.equal(document.activeElement, triggerNode);
  assert.equal(triggerNode.connected, true);

  editor.draw(false);
  editor.run(250);
  editor.draw(false);
  assert.equal(document.activeElement, pageTrigger);
});

test('shared Modal leaves initial focus alone and cancels stale close work on reopen', () => {
  const initialTrigger = new ModalNode(null, 'initial trigger');
  const initialDocument = createModalDocument(initialTrigger);
  initialTrigger.document = initialDocument;
  const initiallyClosed = createModalHarness(initialDocument);
  initiallyClosed.draw(false);
  initiallyClosed.run(250);
  initiallyClosed.draw(false);
  assert.equal(initialTrigger.focusCalls, 0);

  const pageTrigger = new ModalNode(null, 'page trigger');
  const document = createModalDocument(pageTrigger);
  pageTrigger.document = document;
  const modal = createModalHarness(document);
  modal.open();
  assert.equal(document.activeElement, modal.contentNode);
  modal.draw(false);
  assert.equal(modal.pendingTimers(250), 1);
  modal.draw(true);
  assert.equal(modal.pendingTimers(250), 0, 'reopen cancels the stale close timer');
  modal.run(250);
  modal.draw(true);
  assert.ok(walk(modal.tree, 'div').some((node) => node.props.role === 'dialog'));
  assert.equal(pageTrigger.focusCalls, 0);

  modal.draw(false);
  modal.run(250);
  modal.draw(true);
  assert.equal(pageTrigger.focusCalls, 0, 'an opened modal does not run post-close restoration');
  modal.draw(true);
  assert.equal(document.activeElement, modal.contentNode);
});

test('record enabled and timing mutations use exact narrow methods and preserve sibling records', async () => {
  const sibling = record('00000000-0000-4000-8000-000000000002', { name: 'Sibling' });
  for (const patch of [{ enabled: false }, { intervalHours: 12, customSchedule: null }]) {
    const root = configuration([record(), sibling]);
    const snapshot = structuredClone(root);
    const calls = [],
      confirmed = [];
    await arrow(detailSource, 'saveServiceConfig', {
      pending: { current: new Set() },
      disabled: false,
      schedule: root.steam.schedules.map((item) => ({
        ...item,
        scheduleId: item.id,
        serviceId: 'Steam'
      })),
      getPersistentServiceId: () => 'Steam',
      setPendingKeys: () => undefined,
      setPatches: () => undefined,
      setError: (error) => assert.equal(error, null),
      getErrorMessage: (error) => error.message,
      confirmRecord: (...args) => confirmed.push(args),
      ApiService: {
        setScheduledPrefillScheduleEnabled: async (...args) => {
          calls.push(['enabled', ...args]);
          return configuration([{ ...record(), ...patch }, sibling]);
        },
        setScheduledPrefillScheduleTiming: async (...args) => {
          calls.push(['timing', ...args]);
          return { status: 'saved', saved: configuration([{ ...record(), ...patch }, sibling]) };
        }
      }
    })('steam', record().id, patch);
    assert.deepEqual(
      calls,
      patch.enabled !== undefined
        ? [['enabled', 'Steam', record().id, false]]
        : [['timing', 'Steam', record().id, 12, null, undefined]]
    );
    assert.deepEqual(confirmed, [['steam', { ...record(), ...patch }, true]]);
    assert.deepEqual(root, snapshot);
  }
});

test('editor and shared persistence commits never write the full configuration', async () => {
  const calls = [];
  const sibling = record('00000000-0000-4000-8000-000000000002', { name: 'Sibling' });
  const root = configuration([record(), sibling]);
  const snapshot = structuredClone(root);
  const f = modalSession();
  const target = { opening: 1, serviceKey: 'steam', scheduleId: record().id, create: false };
  f.refs.current.current = target;
  await arrow(configModalSource, 'commitSave', {
    ...f.bindings,
    target,
    config: record(),
    saving: false,
    missing: false,
    getPersistentServiceId: () => 'Steam',
    onClose: () => undefined,
    saveRefused: async (from) => {
      calls.push(['record', 'Steam', record(), from]);
      return { status: 'saved', saved: root };
    }
  })();
  await arrow(sharedSource, 'save', {
    saving: false,
    clearing: false,
    clearPending: false,
    session: { current: { opened: true, id: 1 } },
    days: null,
    mode: 'fullPersistence',
    dirty: { current: { days: false, mode: true } },
    saved: { current: { days: null, mode: 'keepAcrossRestart' } },
    revisions: { current: { days: 0, mode: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    setSaving: () => undefined,
    setMode: () => undefined,
    setReadErrors: () => undefined,
    setSaveErrors: () => undefined,
    setPartlySaved: () => undefined,
    onClose: () => undefined,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    containers: { loadPersistentContainers: () => undefined },
    ApiService: {
      updatePersistentPrefillValidity: () => assert.fail('unrelated validity write'),
      setScheduledPrefillPersistence: async (...args) => {
        calls.push(['mode', ...args]);
        return { ...root, persistenceMode: 'fullPersistence' };
      }
    }
  })();
  assert.deepEqual(calls, [
    ['record', 'Steam', record(), record()],
    ['mode', 'fullPersistence']
  ]);
  assert.deepEqual(root, snapshot);
});

test('outer editor composes record controls and selection save and clear remain local', async () => {
  const runtime = hooks();
  const t = (key) => key;
  const section = component(platformSectionSource, 'ScheduledPrefillPlatformSection', {
    useTranslation: () => ({ t }),
    useRef: runtime.useRef,
    Button: 'Button',
    Badge: 'Badge',
    Tooltip: 'Tooltip',
    ScheduledPrefillGameFields: 'GameFields',
    ScheduledPrefillDownloadFields: 'DownloadFields',
    ScheduledPrefillNotificationFields: 'NotificationFields',
    ScheduledPrefillScheduleFields: 'ScheduleFields'
  });
  const panel = component(panelSource, 'ScheduledPrefillPlatformsPanel', {
    useTranslation: () => ({ t }),
    FormField: ({ children }) => children[0]({ id: 'name' }),
    TextInput: 'TextInput',
    ToggleSwitch: 'ToggleSwitch',
    noAutofill: {},
    ScheduledPrefillPlatformSection: section
  });
  const calls = [];
  const ApiService = new Proxy(
    {
      getPersistentPrefillGames: async (...args) => {
        calls.push(args);
        return {
          games: [
            { appId: '10', name: 'Known' },
            { appId: '20', name: 'New' }
          ],
          cachedAppIds: ['10'],
          outdatedAppIds: [],
          unknownAppIds: []
        };
      }
    },
    { get: (target, key) => target[key] ?? (() => assert.fail('forbidden editor API: ' + key)) }
  );
  const render = component(configModalSource, 'ScheduledPrefillConfigModal', {
    ...runtime,
    useTranslation: () => ({ t }),
    useScrollAreaHeight: () => [() => undefined, 400],
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useReconnectRefetch: () => undefined,
    useConnectionLost: () => false,
    useRefusedSave: () => ({
      save: () => undefined,
      latest: { current: null },
      refusal: null,
      putBack: () => undefined,
      startOver: () => undefined
    }),
    ChangedElsewhereAlert: 'ChangedElsewhereAlert',
    isSameSchedule: (left, right) => JSON.stringify(left) === JSON.stringify(right),
    isSamePrefillSchedule: (left, right) => JSON.stringify(left) === JSON.stringify(right),
    Modal: 'Modal',
    Button: 'Button',
    Alert: 'Alert',
    CustomScrollbar: 'Scrollbar',
    ConfirmationModal: 'ConfirmationModal',
    LoadingSpinner: 'LoadingSpinner',
    GameSelectionModal: 'GameSelectionModal',
    ScheduledPrefillPlatformsPanel: panel,
    ApiService,
    isAbortError: () => false,
    ApiError: Error,
    getErrorMessage: (error) => error.message,
    getPersistentServiceId: () => 'Steam',
    isScheduledPrefillAnonymousService: () => false,
    resolveCachedAppIds: (_previous, current) => current,
    completeCacheApps,
    groupCacheApps,
    markCacheAppsUnknown,
    validateServiceConfig: () => null
  });
  const props = {
    target: {
      opening: 1,
      serviceKey: 'steam',
      scheduleId: record().id,
      name: 'Evening',
      create: true,
      schedule: record()
    },
    container: {
      sessionId: 'session',
      isRunning: true,
      isAuthenticated: true,
      needsRelogin: false
    },
    identity: 'owner',
    onClose: () => undefined,
    onSaved: () => undefined,
    onLoaded: () => undefined
  };
  runtime.render(render, props);
  let tree = runtime.render(render, props);
  assert.equal(walk(tree, 'GameFields').length, 1);
  assert.equal(walk(tree, 'DownloadFields').length, 1);
  assert.equal(walk(tree, 'ScheduleFields').length, 1);
  assert.equal(walk(tree, 'NotificationFields').length, 1);
  for (const forbidden of [
    'ActionMenu',
    'PersistentCard',
    'Downloads',
    'ActivityModal',
    'ContainerSettings'
  ])
    assert.equal(walk(tree, forbidden).length, 0);
  const labels = walk(tree, 'Button').map(textOf);
  assert.deepEqual(labels, [
    baseKey + '.actions.selectGames',
    baseKey + '.actions.clearGames',
    'common.cancel',
    baseKey + '.actions.save'
  ]);
  const selectGamesTrigger = walk(tree, 'span').find((node) =>
    node.props.className?.includes('scheduled-prefill-record-games__select-trigger')
  );
  const focusCalls = [];
  const focusOwner = {
    focus: (options) => focusCalls.push(options)
  };
  selectGamesTrigger.props.ref.current = focusOwner;
  assert.equal(selectGamesTrigger.props.tabIndex, -1);
  assert.equal(walk(tree, 'Button')[0].props.disabled, false);
  walk(tree, 'Button')[0].props.onClick();
  assert.deepEqual(focusCalls, [{ preventScroll: true }]);
  await flush();
  tree = runtime.render(render, props);
  assert.equal(walk(tree, 'GameSelectionModal')[0].props.opened, true);
  await walk(tree, 'GameSelectionModal')[0].props.onSave(['20']);
  tree = runtime.render(render, props);
  assert.deepEqual(walk(tree, 'GameSelectionModal')[0].props.selectedAppIds, [
    'not-in-library',
    '20'
  ]);
  props.container = { ...props.container, isAuthenticated: false };
  runtime.render(render, props);
  tree = runtime.render(render, props);
  const retained = walk(tree, 'GameSelectionModal')[0].props;
  const loginTrigger = walk(tree, 'span').find((node) =>
    node.props.className?.includes('scheduled-prefill-record-games__select-trigger')
  );
  assert.equal(retained.opened, true);
  assert.equal(retained.games.length, 2);
  assert.deepEqual(retained.unknownAppIds, ['10']);
  assert.equal(retained.onRescan, undefined, 'Rescan is offered while no library can be read');
  assert.deepEqual(retained.selectedAppIds, ['not-in-library', '20']);
  assert.equal(calls.length, 1);
  assert.equal(loginTrigger.props.ref, selectGamesTrigger.props.ref);
  assert.equal(loginTrigger.props.ref.current, focusOwner);
  assert.equal(loginTrigger.props.tabIndex, 0);
  assert.ok(loginTrigger.props['aria-describedby']);
  assert.equal(walk(tree, 'Button')[0].props.disabled, true);
  props.container = { ...props.container, isAuthenticated: true };
  runtime.render(render, props);
  await flush();
  tree = runtime.render(render, props);
  assert.equal(walk(tree, 'GameSelectionModal')[0].props.opened, true);
  assert.equal(calls.length, 2);
  runtime.render(render, props);
  assert.equal(calls.length, 2);
  props.container = { ...props.container, isAuthenticated: false, authUnknown: true };
  runtime.render(render, props);
  tree = runtime.render(render, props);
  assert.equal(walk(tree, 'Button')[0].props.disabled, false);
  assert.equal(walk(tree, 'GameSelectionModal')[0].props.opened, true);
  assert.deepEqual(walk(tree, 'GameSelectionModal')[0].props.unknownAppIds, []);
  assert.equal(calls.length, 2);
  props.container = { ...props.container, isAuthenticated: true, authUnknown: false };
  runtime.render(render, props);
  tree = runtime.render(render, props);
  walk(tree, 'Button')[1].props.onClick();
  tree = runtime.render(render, props);
  assert.deepEqual(walk(tree, 'GameSelectionModal')[0].props.selectedAppIds, []);
  assert.equal(calls.length, 2);
  await walk(tree, 'GameSelectionModal')[0].props.onRescan();
  assert.equal(calls.length, 3, 'Rescan does not read the library again');
  props.container = { ...props.container, isRunning: false };
  runtime.render(render, props);
  tree = runtime.render(render, props);
  assert.equal(walk(tree, 'GameSelectionModal')[0].props.onRescan, undefined);
  runtime.unmount();
});

test('retained login callback refuses a changed account before any mutation', async () => {
  const attempted = [];
  const act = arrow(containerSource, 'act', {
    privateAvailabilityIdentity: 'account-a',
    privateAvailabilityIdentityRef: { current: 'account-b' },
    attempts: { current: new Map() },
    setActions: () => attempted.push('actions'),
    setErrors: () => attempted.push('errors')
  });
  await arrow(containerSource, 'handlePersistentLogin', { act })('epic', true);
  assert.deepEqual(attempted, []);
});

test('passive Manage leaves cached persistent login state untouched', async () => {
  const reconciled = [];
  const targets = [];
  const login = { current: new Map() };
  const run = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useEffect',
      'const reconcile = async () =>'
    ),
    {
      opened: true,
      activeService: 'epic',
      persistentLoginTarget: null,
      login,
      privateAvailabilityIdentityRef: { current: 'owner' },
      persistentContainerByServiceRef: {
        current: new Map([
          ['Epic', { sessionId: 'epic-session', isRunning: true, isAuthenticated: false }]
        ])
      },
      hasActivePersistentLogin: () => false,
      isPersistentLoginDismissed: () => false,
      getPersistentServiceId: () => 'Epic',
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
      reconcilePersistentLoginFromServer: async (...args) => {
        reconciled.push(args);
        return 'unavailable';
      },
      setPersistentLoginTarget: (value) => targets.push(value),
      t: (key) => key
    }
  );

  const cleanup = run();
  await flush();
  cleanup?.();
  assert.deepEqual(reconciled, []);
  assert.deepEqual(targets, []);

  login.current.set('epic', {
    serviceKey: 'epic',
    sessionId: 'epic-session',
    identity: 'owner',
    visible: false
  });
  const reopenedCleanup = run();
  await flush();
  reopenedCleanup?.();
  assert.deepEqual(reconciled, []);
  assert.deepEqual(targets, []);
});

test('account and container session replacement revoke the matching admission', () => {
  const accountAdmission = {
    serviceKey: 'epic',
    sessionId: 'old-epic',
    identity: 'owner-a',
    visible: true
  };
  const accountLogin = { current: new Map([['epic', accountAdmission]]) };
  const accountResets = [];
  let accountTarget = 'epic';
  effect(containerSource, 'privateAvailabilityIdentityAppliedRef.current ===', {
    privateAvailabilityIdentityAppliedRef: { current: 'owner-a' },
    privateAvailabilityIdentity: 'owner-b',
    login: accountLogin,
    getPersistentServiceId: () => 'Epic',
    getPersistentLoginState: () => ({ sessionId: 'old-epic' }),
    getPersistentLoginStartRequest: () => undefined,
    resetPersistentLoginState: (service) => accountResets.push(service),
    setPersistentLoginTarget: (update) => {
      accountTarget = update(accountTarget);
    },
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    isPersistentLoginIntegrationReuse: () => false,
    isScheduledPrefillAccountService: () => true
  })();
  assert.equal(accountAdmission.visible, false);
  assert.equal(accountLogin.current.size, 0);
  assert.deepEqual(accountResets, ['Epic']);
  assert.equal(accountTarget, null);

  const sessionAdmission = {
    serviceKey: 'steam',
    sessionId: 'old-steam',
    identity: 'owner-b',
    visible: true
  };
  const sessionLogin = { current: new Map([['steam', sessionAdmission]]) };
  const sessionResets = [];
  let sessionTarget = 'steam';
  effect(containerSource, 'const timers = stopCleanupTimersRef.current', {
    opened: true,
    persistentContainers: [{ sessionId: 'new-steam', isRunning: true, isAuthenticated: false }],
    stopCleanupTimersRef: { current: new Map() },
    login: sessionLogin,
    persistentContainerByService: new Map([
      ['Steam', { sessionId: 'new-steam', isRunning: true, isAuthenticated: false }]
    ]),
    persistentContainerByServiceRef: {
      current: new Map([
        ['Steam', { sessionId: 'new-steam', isRunning: true, isAuthenticated: false }]
      ])
    },
    PERSISTENT_PREFILL_SERVICES: [{ key: 'steam', service: 'Steam' }],
    resetPersistentLoginState: (service) => sessionResets.push(service),
    setPersistentLoginTarget: (update) => {
      sessionTarget = update(sessionTarget);
    },
    hasActivePersistentLogin: () => true,
    SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS: 1000,
    setTimeout,
    clearTimeout
  })();
  assert.equal(sessionAdmission.visible, false);
  assert.equal(sessionLogin.current.size, 0);
  assert.deepEqual(sessionResets, ['Steam']);
  assert.equal(sessionTarget, null);
});

test('an account change drops the leaving account sign-in failure that no session holds', () => {
  const resets = [];
  effect(containerSource, 'privateAvailabilityIdentityAppliedRef.current ===', {
    privateAvailabilityIdentityAppliedRef: { current: 'owner-a' },
    privateAvailabilityIdentity: 'owner-b',
    login: {
      current: new Map([
        [
          'steam',
          {
            serviceKey: 'steam',
            sessionId: 'steam-session',
            identity: 'owner-a',
            visible: true
          }
        ]
      ])
    },
    getPersistentServiceId: () => 'Steam',
    // The open-tab clock ended the sign-in: the store is at rest with its failure and no session.
    getPersistentLoginState: () => ({
      sessionId: null,
      error: { text: 'prefill.persistent.loginTimedOut' }
    }),
    getPersistentLoginStartRequest: () => undefined,
    resetPersistentLoginState: (service) => resets.push(service),
    setPersistentLoginTarget: () => undefined,
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    isPersistentLoginIntegrationReuse: () => false,
    isScheduledPrefillAccountService: () => true
  })();
  assert.deepEqual(resets, ['Steam'], 'the next account would see the leaving account failure');
});

test('same-session authenticated status completes the admitted login without retiring its identity', () => {
  const admission = {
    serviceKey: 'steam',
    sessionId: 'steam-session',
    identity: 'owner',
    visible: true
  };
  const login = { current: new Map([['steam', admission]]) };
  const authenticated = [];
  const resets = [];
  let target = 'steam';
  effect(containerSource, 'const timers = stopCleanupTimersRef.current', {
    opened: true,
    persistentContainers: [{ sessionId: 'steam-session', isRunning: true, isAuthenticated: true }],
    stopCleanupTimersRef: { current: new Map() },
    login,
    persistentContainerByService: new Map([
      ['Steam', { sessionId: 'steam-session', isRunning: true, isAuthenticated: true }]
    ]),
    persistentContainerByServiceRef: {
      current: new Map([
        ['Steam', { sessionId: 'steam-session', isRunning: true, isAuthenticated: true }]
      ])
    },
    PERSISTENT_PREFILL_SERVICES: [{ key: 'steam', service: 'Steam' }],
    getPersistentLoginState: () => ({ sessionId: 'steam-session' }),
    getPersistentLoginStartRequest: () => undefined,
    markPersistentLoginAuthenticated: (service) => authenticated.push(service),
    resetPersistentLoginState: (service) => resets.push(service),
    setPersistentLoginTarget: (update) => {
      target = update(target);
    },
    hasActivePersistentLogin: () => true,
    SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS: 1000,
    setTimeout,
    clearTimeout
  })();
  assert.equal(admission.visible, false);
  assert.equal(login.current.size, 0);
  assert.deepEqual(authenticated, ['Steam']);
  assert.deepEqual(resets, []);
  assert.equal(target, null);
});

test('logout keeps the shared container running on refusal and succeeds on retry while Stop stays separate', async () => {
  const container = {
    service: 'Steam',
    sessionId: 'steam-session',
    isRunning: true,
    isAuthenticated: true
  };
  const persistentContainerByServiceRef = { current: new Map([['Steam', container]]) };
  const containersByServiceKey = new Map([['steam', container]]);
  const attempts = { current: new Map() };
  let actions = {};
  let errors = {};
  let errorActions = {};
  let target = 'steam';
  const calls = [];
  const replies = [{ forgotten: false }, { forgotten: true }];
  const ApiService = {
    logoutPersistentPrefillContainer: async (...args) => {
      calls.push(['logout', ...args]);
      return replies.shift();
    },
    stopPersistentPrefillContainer: async (...args) => {
      calls.push(['stop', ...args]);
    },
    startPersistentPrefillContainer: async (...args) => {
      calls.push(['start', ...args]);
    }
  };
  const act = arrow(containerSource, 'act', {
    privateAvailabilityIdentity: 'owner',
    privateAvailabilityIdentityRef: { current: 'owner' },
    attempts,
    view: { current: { service: 'steam' } },
    persistentContainerByServiceRef,
    getPersistentServiceId: () => 'Steam',
    setActions: (update) => {
      actions = update(actions);
    },
    setErrors: (update) => {
      errors = shownTexts(update(errors));
    },
    failedWith,
    isUnansweredError,
    setErrorActions: (update) => {
      errorActions = update(errorActions);
    },
    waitForContainerList: containerListWait(),
    loadPersistentContainers: async () => calls.push(['load']),
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message
  });
  const bindings = {
    containersByServiceKey,
    act,
    getPersistentServiceId: () => 'Steam',
    hasActivePersistentLogin: () => false,
    endPersistentLogin: async () => true,
    ApiService,
    t: (key) => key,
    login: { current: new Map() },
    resetPersistentLoginState: (service) => calls.push(['reset', service]),
    setPersistentLoginTarget: (update) => {
      target = update(target);
    },
    setStoppedSessions: () => undefined,
    signedInLogoutsRef: { current: new Set() },
    persistentContainerByServiceRef
  };
  const logout = arrow(containerSource, 'handleLogoutPersistent', bindings);
  const stop = arrow(containerSource, 'handleStopPersistent', bindings);

  await logout('steam');
  assert.equal(errors.steam, 'management.auth.errors.logoutFailed');
  assert.equal(errorActions.steam, 'logout');
  assert.equal(actions.steam, undefined);
  assert.deepEqual(
    calls.filter(([name]) => name === 'logout'),
    [['logout', 'Steam', 'steam-session']]
  );
  assert.equal(
    calls.some(([name]) => name === 'start' || name === 'stop'),
    false
  );
  assert.equal(target, 'steam');

  await logout('steam');
  assert.equal(errors.steam, undefined);
  assert.equal(errorActions.steam, undefined);
  assert.deepEqual(
    calls.filter(([name]) => name === 'logout'),
    [
      ['logout', 'Steam', 'steam-session'],
      ['logout', 'Steam', 'steam-session']
    ]
  );
  assert.equal(calls.filter(([name]) => name === 'load').length, 1);
  assert.equal(calls.filter(([name]) => name === 'reset').length, 1);
  assert.equal(target, null);

  await stop('steam');
  assert.deepEqual(
    calls.filter(([name]) => name === 'stop'),
    [['stop', 'steam-session']]
  );
  assert.equal(
    calls.some(([name]) => name === 'start'),
    false
  );
});

test('a failed Stop keeps its error when a list reload no longer holds the stopping session', async () => {
  const run = async (action, reloaded) => {
    const persistentContainerByServiceRef = {
      current: new Map([['Steam', { service: 'Steam', sessionId: 'steam-session' }]])
    };
    let errors = {};
    let errorActions = {};
    const act = arrow(containerSource, 'act', {
      privateAvailabilityIdentity: 'owner',
      privateAvailabilityIdentityRef: { current: 'owner' },
      attempts: { current: new Map() },
      view: { current: { service: 'steam' } },
      persistentContainerByServiceRef,
      getPersistentServiceId: () => 'Steam',
      setActions: () => undefined,
      setErrors: (update) => {
        errors = shownTexts(update(errors));
      },
      failedWith,
      isUnansweredError,
      setErrorActions: (update) => {
        errorActions = update(errorActions);
      },
      loadPersistentContainers: async () => undefined,
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message
    });
    await act('steam', action, async () => {
      persistentContainerByServiceRef.current = reloaded;
      throw new Error('removal failed');
    });
    return { error: errors.steam, errorAction: errorActions.steam };
  };

  assert.deepEqual(await run('stop', new Map()), {
    error: 'removal failed',
    errorAction: 'stop'
  });
  assert.deepEqual(
    await run('stop', new Map([['Steam', { service: 'Steam', sessionId: 'replacement' }]])),
    { error: undefined, errorAction: undefined }
  );
  assert.deepEqual(await run('logout', new Map()), { error: undefined, errorAction: undefined });
});

test('a kept Stop error leaves once another session is listed for its service', async () => {
  const replaced = mountContainers([steamContainer('old')]);
  let state = await replaced.settle();
  await state.handleStopPersistent('steam');
  state = await replaced.settle();
  assert.equal(state.errors.steam, 'removal failed');
  state = await replaced.reload(state, []);
  assert.equal(state.errors.steam, 'removal failed');
  assert.equal(state.errorActions.steam, 'stop');
  state = await replaced.reload(state, [steamContainer('new')]);
  assert.equal(state.errors.steam, undefined);
  assert.equal(state.errorActions.steam, undefined);
  replaced.unmount();
});

test('a Stop error is kept when a list reload without its session answers before the Stop does', async () => {
  const held = mountContainers([steamContainer('old')]);
  let state = await held.settle();
  const answer = deferred();
  held.api.stopPersistentPrefillContainer = () => answer.promise;
  const stopping = state.handleStopPersistent('steam');
  state = await held.reload(state, []);
  answer.reject(new Error('removal failed'));
  await stopping;
  state = await held.settle();
  assert.equal(state.errors.steam, 'removal failed');
  assert.equal(state.errorActions.steam, 'stop');
  held.unmount();
});

test('a kept Stop error stays through a reload without its session and leaves on a reconnect refetch without it', async () => {
  const listing = mountContainers([steamContainer('old')]);
  let state = await listing.settle();
  await state.handleStopPersistent('steam');
  state = await listing.reload(state, []);
  assert.equal(state.errors.steam, 'removal failed');
  assert.equal(state.errorActions.steam, 'stop');
  const getContainers = listing.api.getPersistentPrefillContainers;
  listing.api.getPersistentPrefillContainers = async () => {
    throw new Error('offline');
  };
  state = await listing.reconnect([]);
  assert.equal(state.errors.steam, 'removal failed');
  listing.api.getPersistentPrefillContainers = getContainers;
  state = await listing.reconnect([]);
  assert.equal(state.errors.steam, undefined);
  assert.equal(state.errorActions.steam, undefined);
  listing.unmount();
});

test('a failed Stop leaves no active run on the card once the list drops its session', async () => {
  const running = mountContainers([
    { ...steamContainer('old'), runs: [activityRun('run-1', 'running', { sessionId: 'old' })] }
  ]);
  let state = await running.settle();
  await state.handleStopPersistent('steam');
  state = await running.reload(state, []);
  assert.equal(state.containersByServiceKey.get('steam'), undefined);
  assert.deepEqual(state.persistentContainers, []);
  running.unmount();
});

test('a kept Stop error leaves once the teardown of its own session ends', async () => {
  const finished = mountContainers([steamContainer('old')]);
  let state = await finished.settle();
  await state.handleStopPersistent('steam');
  state = await finished.reload(state, []);
  finished.emit('DaemonSessionTerminated', { sessionId: 'other', reason: 'stopped' });
  state = finished.draw();
  assert.equal(state.errors.steam, 'removal failed');
  finished.emit('DaemonSessionTerminated', { sessionId: 'old', reason: 'stopped' });
  state = finished.draw();
  assert.equal(state.errors.steam, undefined);
  assert.equal(state.errorActions.steam, undefined);
  finished.unmount();
});

test('a retried card action keeps its last error on the card until the retry ends', async () => {
  const card = mountContainers([]);
  let state = await card.settle();
  card.api.startPersistentPrefillContainer = async () => {
    throw new Error('start failed');
  };
  await state.handleStartPersistent('steam');
  state = card.draw();
  assert.equal(state.errors.steam, 'start failed');

  const retry = deferred();
  card.api.startPersistentPrefillContainer = () => retry.promise;
  const pending = state.handleStartPersistent('steam');
  state = card.draw();
  assert.equal(state.actions.steam, 'start');
  assert.equal(state.errors.steam, 'start failed');
  assert.equal(state.errorActions.steam, 'start');
  retry.reject(new Error('start failed again'));
  await pending;
  state = card.draw();
  assert.equal(state.errors.steam, 'start failed again');

  card.api.startPersistentPrefillContainer = async () => undefined;
  await state.handleStartPersistent('steam');
  state = await card.settle();
  assert.equal(state.errors.steam, undefined);
  assert.equal(state.errorActions.steam, undefined);
  card.unmount();
});

/** The five actions of a container's card that read the container list once the server has answered. */
const LIST_READING_ACTIONS = {
  Start: {
    request: 'startPersistentPrefillContainer',
    press: (state) => state.handleStartPersistent('steam'),
    busy: (state) => state.actions.steam === 'start'
  },
  Stop: {
    request: 'stopPersistentPrefillContainer',
    press: (state) => state.handleStopPersistent('steam'),
    busy: (state) => state.actions.steam === 'stop'
  },
  'Log out': {
    request: 'logoutPersistentPrefillContainer',
    answer: { forgotten: true },
    press: (state) => state.handleLogoutPersistent('steam'),
    busy: (state) => state.actions.steam === 'logout'
  },
  'Cancel of a run': {
    request: 'cancelPersistentPrefill',
    press: (state) => state.handleCancelPersistentDownload('steam', 'run-1'),
    busy: (state) => state.cancelingRunIds.includes('run-1')
  },
  'End of a reconnecting run': {
    request: 'endReconnectingPersistentRun',
    press: (state) => state.handleEndReconnectingRun('steam', 'run-1'),
    busy: (state) => state.endingRunIds.includes('run-1')
  }
};

/**
 * A signed-in Steam container with one reconnecting run, on a mocked clock. `reads` holds every list
 * read sent after the first one, open until the test answers it.
 */
const cardOnMockedClock = async (t, { request, answer }) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  const list = [
    {
      ...steamContainer('session'),
      isAuthenticated: true,
      runs: [activityRun('run-1', 'running', { sessionId: 'session', recovering: true })]
    }
  ];
  const card = mountContainers(list, {
    ...NO_LOGIN_STORE,
    isPrefillRunActive: (run) => run.snapshot.state === 'running',
    isUnansweredError: () => false
  });
  t.after(card.unmount);
  const state = await card.settle();
  const reads = [];
  card.api.getPersistentPrefillContainers = () => {
    const read = deferred();
    reads.push(read);
    return read.promise;
  };
  card.api[request] = async () => answer;
  return { card, state, reads, list };
};

for (const [name, action] of Object.entries(LIST_READING_ACTIONS)) {
  test(`${name}: the button is free 30 s after the answer while the container list never comes`, async (t) => {
    const { card, state, reads } = await cardOnMockedClock(t, action);

    // A push from the server sends a list read first, so the action's own read waits behind it.
    card.emit('SteamDaemonSessionUpdated', { isPersistent: true, sessionId: 'session' });
    t.mock.timers.tick(500);
    assert.equal(reads.length, 1, 'the push sent no list read');

    void action.press(state);
    assert.equal(action.busy(await card.settle()), true, 'the press did nothing');
    t.mock.timers.tick(29_999);
    assert.equal(action.busy(await card.settle()), true, 'the button gave up before the limit');
    t.mock.timers.tick(1);
    assert.equal(action.busy(await card.settle()), false, 'the button is still busy');
    assert.equal(card.draw().errors.steam, undefined, 'a late list is no failure of the action');
  });

  test(`${name}: a container list that answers in time frees the button and leaves no timer`, async (t) => {
    const asked = [];
    const timers = new Set();
    const { card, state, reads, list } = await cardOnMockedClock(t, action);
    t.mock.method(globalThis, 'setTimeout', (_run, ms) => {
      const timer = { ms };
      asked.push(ms);
      timers.add(timer);
      return timer;
    });
    t.mock.method(globalThis, 'clearTimeout', (timer) => timers.delete(timer));

    void action.press(state);
    assert.equal(action.busy(await card.settle()), true);
    assert.equal(reads.length, 1);
    reads[0].resolve(list);
    assert.equal(action.busy(await card.settle()), false);
    assert.deepEqual(asked, [30_000]);
    assert.deepEqual([...timers], []);
  });
}

test('the container list is asked for with the limit, with and without a signal of the caller', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const api = await loadApi('container-list-limit');
  t.mock.method(console, 'error', () => undefined);
  t.mock.method(
    globalThis,
    'fetch',
    (_url, { signal }) =>
      new Promise((_resolve, reject) => {
        signal?.addEventListener('abort', () => reject(signal.reason), { once: true });
      })
  );
  for (const [caller, signal] of [
    ['without a signal', undefined],
    ['with a signal', new AbortController().signal]
  ]) {
    let ending = 'still out';
    void api.getPersistentPrefillContainers(signal).then(
      () => (ending = 'answered'),
      (error) => (ending = error.name)
    );
    assert.deepEqual(timeouts.splice(0), [30_000], caller);
    controllers.pop().abort(new DOMException('The operation timed out.', 'TimeoutError'));
    await flush();
    await flush();
    assert.equal(ending, 'TimeoutError', caller);
  }
});

test('settled empty container status does not re-enter initial loading during refresh', async () => {
  const second = deferred();
  const responses = [Promise.resolve([]), second.promise];
  let snapshot = null;
  const loading = [];
  const load = arrow(containerSource, 'loadPersistentContainers', {
    persistentContainersRequestRef: { current: null },
    persistentContainersRef: { current: null },
    ApiService: {
      getPersistentPrefillContainers: () => responses.shift()
    },
    mergePrefillRuns: (_previous, next) => next,
    isAbortError: () => false,
    setPersistentContainers: (update) => {
      snapshot = typeof update === 'function' ? update(snapshot) : update;
    },
    setPersistentError: () => undefined,
    setLoadingPersistentContainers: (value) => loading.push(value),
    setRetryingPersistentContainers: () => undefined
  });

  await load();
  assert.deepEqual(snapshot, []);
  const pending = load();
  assert.equal(loading.at(-1), false);
  second.resolve([]);
  await pending;
});

test('container refresh failure retains its snapshot and still drains one trailing request', async () => {
  const first = deferred();
  const trailing = deferred();
  const responses = [first.promise, trailing.promise];
  let snapshot = [{ service: 'Epic', sessionId: 'existing', runs: [] }];
  let readError = null;
  let calls = 0;
  const load = arrow(containerSource, 'loadPersistentContainers', {
    persistentContainersRequestRef: { current: null },
    persistentContainersRef: { current: snapshot },
    ApiService: {
      getPersistentPrefillContainers: () => {
        calls += 1;
        return responses.shift();
      }
    },
    mergePrefillRuns: (_previous, next) => next,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    setPersistentContainers: (update) => {
      snapshot = update(snapshot);
    },
    setPersistentError: (value) => {
      readError = value;
    },
    setLoadingPersistentContainers: () => undefined,
    setRetryingPersistentContainers: () => undefined
  });

  const pending = load();
  load();
  load();
  first.reject(new Error('stale failure'));
  await flush();
  assert.equal(calls, 2);
  assert.equal(snapshot[0].sessionId, 'existing');
  assert.equal(readError, null);

  trailing.resolve([{ service: 'Epic', sessionId: 'confirmed', runs: [] }]);
  await pending;
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(calls, 2);
  assert.equal(snapshot[0].sessionId, 'confirmed');
  assert.equal(readError, null);
});

test('availability retains same-owner snapshots and isolates one service failure through retry', async () => {
  let availability = new Map([
    ['steam', { available: true }],
    ['epic', { available: true }],
    ['xbox', { available: false }]
  ]);
  let errors = {};
  let availabilityIdentity = 'owner';
  let errorsIdentity = 'owner';
  const loading = [];
  const replies = new Map([
    ['Steam', () => Promise.resolve({ available: false })],
    ['Epic', () => Promise.reject(new Error('epic unavailable'))],
    ['Xbox', () => Promise.resolve({ available: true })]
  ]);
  const bindings = {
    integrationLoginRequestRef: { current: null },
    privateAvailabilityIdentityRef: { current: 'owner' },
    integrationLoginAvailabilityIdentityRef: { current: 'owner' },
    integrationLoginErrorsIdentityRef: { current: 'owner' },
    failedAttempt,
    canUseSavedLogin: true,
    requiresIndividualAccount: false,
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    getPersistentServiceId: (service) => service[0].toUpperCase() + service.slice(1),
    ApiService: {
      getPersistentIntegrationLoginAvailability: (service) => replies.get(service)()
    },
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    noteSavedLogin: () => undefined,
    setIntegrationLoginAvailabilityByService: (update) => {
      availability = update(availability);
    },
    setIntegrationLoginAvailabilityIdentity: (value) => {
      availabilityIdentity = value;
      bindings.integrationLoginAvailabilityIdentityRef.current = value;
    },
    setIntegrationLoginErrors: (update) => {
      errors = typeof update === 'function' ? update(errors) : update;
    },
    setIntegrationLoginErrorsIdentity: (value) => {
      errorsIdentity = value;
      bindings.integrationLoginErrorsIdentityRef.current = value;
    },
    setLoadingIntegrationLoginAvailability: (value) => loading.push(value)
  };
  const load = arrow(containerSource, 'readIntegrationLoginAvailability', bindings);

  await load();
  assert.equal(availability.get('steam').available, false);
  assert.equal(availability.get('epic').available, true);
  assert.equal(availability.get('xbox').available, true);
  assert.equal(errors.epic?.text, 'epic unavailable');
  assert.equal(availabilityIdentity, 'owner');
  assert.equal(errorsIdentity, 'owner');
  assert.equal(loading[0], false);

  const retry = deferred();
  replies.set('Epic', () => retry.promise);
  const pending = load();
  await flush();
  assert.equal(errors.epic?.text, 'epic unavailable');
  retry.resolve({ available: false });
  await pending;
  assert.equal(availability.get('epic').available, false);
  assert.equal(errors.epic, undefined);
});

test('persistent popup close routes revoke only their bound visible admission synchronously', () => {
  for (const route of ['close', 'escape', 'backdrop', 'cancel']) {
    const admitted = {
      serviceKey: 'epic',
      sessionId: 'epic-session',
      identity: 'owner',
      visible: true
    };
    const login = { current: new Map([['epic', admitted]]) };
    let state = { pendingChallenge: { challengeId: 'challenge' }, dismissed: false };
    let target = 'epic';
    const dismiss = arrow(containerSource, 'handleDismissPersistentLogin', {
      renderedLogin: admitted,
      login,
      privateAvailabilityIdentityRef: { current: 'owner' },
      persistentContainerByServiceRef: {
        current: new Map([['Epic', { sessionId: 'epic-session' }]])
      },
      getPersistentServiceId: () => 'Epic',
      hasActivePersistentLogin: () => true,
      updatePersistentLoginState: (_service, update) => {
        state = update(state);
      },
      setPersistentLoginTarget: (update) => {
        target = update(target);
      }
    });

    dismiss();
    assert.equal(admitted.visible, false, route);
    assert.equal(state.dismissed, true, route);
    assert.equal(state.pendingChallenge.challengeId, 'challenge', route);
    assert.equal(target, null, route);
  }
});

test('an old bound popup close cannot revoke an account, session, or explicit-click successor', () => {
  const admitted = {
    serviceKey: 'xbox',
    sessionId: 'old-session',
    identity: 'owner-a',
    visible: true
  };
  const successor = {
    serviceKey: 'xbox',
    sessionId: 'new-session',
    identity: 'owner-b',
    visible: true
  };
  const login = { current: new Map([['xbox', successor]]) };
  const writes = [];
  const dismiss = arrow(containerSource, 'handleDismissPersistentLogin', {
    renderedLogin: admitted,
    login,
    privateAvailabilityIdentityRef: { current: 'owner-b' },
    persistentContainerByServiceRef: {
      current: new Map([['Xbox', { sessionId: 'new-session' }]])
    },
    getPersistentServiceId: () => 'Xbox',
    hasActivePersistentLogin: () => true,
    updatePersistentLoginState: () => writes.push('store'),
    setPersistentLoginTarget: () => writes.push('target')
  });

  dismiss();
  assert.equal(successor.visible, true);
  assert.deepEqual(writes, []);
});

test('a later explicit login click resumes its owned attempt with a new presentation token', async () => {
  const prior = {
    serviceKey: 'epic',
    sessionId: 'epic-session',
    identity: 'owner',
    visible: false
  };
  const login = { current: new Map([['epic', prior]]) };
  const calls = [];
  const handleLogin = arrow(containerSource, 'handlePersistentLogin', {
    act: async (_serviceKey, _action, run) => run(() => true),
    getPersistentServiceId: () => 'Epic',
    persistentContainerByServiceRef: {
      current: new Map([['Epic', { sessionId: 'epic-session', isRunning: true }]])
    },
    visibleIntegrationLoginAvailabilityByService: new Map(),
    visibleIntegrationLoginErrors: {},
    canUseSavedLogin: true,
    privateAvailabilityIdentity: 'owner',
    activeRef: { current: 'epic' },
    hasActivePersistentLogin: () => true,
    getPersistentLoginStartRequest: () => undefined,
    getPersistentLoginState: () => ({ sessionId: 'epic-session' }),
    resetPersistentLoginState: () => calls.push('reset'),
    setPersistentLoginStartSessionId: () => calls.push('start-session'),
    setPersistentLoginTarget: (value) => calls.push(['target', value]),
    requestPersistentLoginAttempt: () => calls.push('request'),
    baseKey,
    t: (key) => key,
    login
  });

  await handleLogin('epic', false);
  assert.notEqual(login.current.get('epic'), prior);
  assert.deepEqual(login.current.get('epic'), {
    serviceKey: 'epic',
    sessionId: 'epic-session',
    identity: 'owner',
    visible: true
  });
  assert.deepEqual(calls, [['target', 'epic'], 'request']);
});

test('same-service request nonces reset the host close guard before a batched reopen', () => {
  const runtime = hooks();
  let nonce = 1;
  let dismissals = 0;
  const render = component(persistentLoginHostSource, 'PersistentLoginHost', {
    useEffect: runtime.useEffect,
    useRef: runtime.useRef,
    useState: runtime.useState,
    SteamPersistentLogin: 'SteamPersistentLogin',
    EpicPersistentLogin: 'EpicPersistentLogin',
    XboxPersistentLogin: 'XboxPersistentLogin',
    SCHEDULED_PREFILL_TRANSIENT_STOP_GRACE_MS: 1000,
    getPersistentServiceId: () => 'Epic',
    usePersistentLoginStoreState: () => ({ sessionId: 'epic-session', pendingChallenge: null }),
    usePersistentLoginRequestNonce: () => nonce,
    hasUnconsumedLoginAttempt: () => true,
    setTimeout,
    clearTimeout
  });
  const props = {
    serviceKey: 'epic',
    isRunning: true,
    isAuthenticated: false,
    onAuthenticated: () => undefined,
    onDismiss: () => {
      dismissals += 1;
    }
  };

  let tree = runtime.render(render, props);
  tree.props.onDismiss();
  nonce += 1;
  tree = runtime.render(render, props);
  tree.props.onDismiss();
  assert.equal(dismissals, 2);
  runtime.unmount();
});

test('each persistent platform routes real modal close and footer cancellation to its owner', () => {
  for (const platform of persistentPlatformSources) {
    let dismissals = 0;
    const resumptions = [];
    const state = { loading: true, hasChallenge: false };
    const actions = { start: () => undefined };
    const render = component(platform.source, platform.name, {
      usePersistentLoginHost: ({ resumeModal }) => {
        resumeModal();
        return true;
      },
      usePersistentLoginStoreState: () => ({ loginDeadline: 123 }),
      [platform.hook]: () => ({
        state,
        actions,
        startLogin: actions.start,
        resumeModal: () => resumptions.push(platform.service)
      }),
      [platform.modal]: platform.modal
    });
    const tree = render({
      isRunning: true,
      isAuthenticated: false,
      onAuthenticated: () => undefined,
      autoStart: true,
      onDismiss: () => {
        dismissals += 1;
      }
    });
    tree.props.onClose();
    tree.props.onCancelLogin();
    assert.equal(dismissals, 2, platform.service);
    assert.deepEqual(resumptions, [platform.service]);
    assert.equal(tree.props.dismissBehavior, 'keep-pending', platform.service);
  }
});

test('container login prompts cancel on X and Escape and ignore backdrop clicks', () => {
  for (const name of ['SteamAuthModal', 'EpicAuthModal', 'XboxAuthModal']) {
    const source = parseSource(`src/components/modals/auth/${name}.tsx`, ts.ScriptKind.TSX);
    const modal = findSoleNode(
      source,
      `${name} Modal`,
      (node) =>
        (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) &&
        node.tagName.getText(source) === 'Modal'
    );
    const attribute = (attributeName) =>
      modal.attributes.properties
        .find((property) => property.name?.getText(source) === attributeName)
        .initializer.expression.getText(source);
    for (const isKeepPending of [true, false]) {
      const bindings = {
        isKeepPending,
        handleExplicitCancel: 'explicit cancel',
        handleCloseModal: 'close'
      };
      const onClose = bindLifted(`() => ${attribute('onClose')}`, bindings)();
      const backdrop = bindLifted(`() => ${attribute('dismissOnBackdrop')}`, bindings)();
      assert.equal(onClose, isKeepPending ? 'explicit cancel' : 'close', name);
      assert.equal(backdrop, !isKeepPending, name);
    }
    assert.equal(source.text.includes('handleSoftClose'), false, name);
  }
});

class TestApiError extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}

/** Renders one finished run's line and opens its details against one failed-games answer. */
async function openRecentRun(run, answer) {
  const runtime = hooks();
  const requests = [];
  const render = component(activitySource, 'ScheduledPrefillRecentRun', {
    ...activityBindings,
    ...runtime,
    useTranslation: () => ({
      t: (key, values) => (values?.appId ? `${key}:${values.appId}` : key)
    }),
    ApiService: {
      getPersistentPrefillRunFailedGames: async (service, runId, signal) => {
        requests.push([service, runId, signal instanceof AbortSignal]);
        if (answer instanceof Error) throw answer;
        return answer;
      }
    },
    ApiError: TestApiError,
    // Distinct from error.message, so the line proves which of the two it shows.
    getErrorMessage: (error) => `shown:${error.status}`
  });
  const props = { run, serviceKey: 'steam' };
  let tree = runtime.render(render, props);
  walk(tree, 'Button')
    .find((node) => node.props['aria-label'] === 'prefill.runs.details')
    .props.onClick();
  runtime.render(render, props);
  await new Promise((resolve) => setImmediate(resolve));
  tree = runtime.render(render, props);
  const failed = walk(tree, 'section')[0];
  return { requests, tree, failed, runtime };
}

test('recent run details request failed games only for a run that can have them', async () => {
  const quiet = await openRecentRun(activityRun('run-ok', 'completed'), []);
  assert.deepEqual(quiet.requests, []);
  assert.equal(quiet.failed, undefined);
  for (const run of [
    activityRun('run-failed', 'failed'),
    activityRun('run-partial', 'completed', { snapshot: { failedApps: 2 } })
  ]) {
    const opened = await openRecentRun(run, []);
    assert.deepEqual(opened.requests, [['steam', run.runId, true]], run.runId);
    assert.ok(textOf(opened.failed).includes(`${baseKey}.activity.noFailedGames`));
  }
});

test('recent run details list each failed game by name or app id with its reason', async () => {
  const { failed } = await openRecentRun(
    activityRun('run-failed', 'failed', { snapshot: { failedApps: 2 } }),
    [
      { appId: '10', name: 'Known Game', reasonKey: 'errors.prefill.gameFailed' },
      { appId: '20', reasonKey: 'errors.prefill.depotMissing' },
      { appId: '30', name: '', reasonKey: 'errors.prefill.depotMissing' }
    ]
  );
  assert.deepEqual(
    walk(failed, 'li').map((item) => item.children.map(textOf)),
    [
      ['Known Game', 'errors.prefill.gameFailed'],
      ['prefill.log.unnamedApp:20', 'errors.prefill.depotMissing'],
      ['prefill.log.unnamedApp:30', 'errors.prefill.depotMissing']
    ]
  );
  assert.equal(walk(failed, 'ErrorBlock').length, 0);
});

test('a missing run record ends without Retry while other failed-games errors can retry', async () => {
  const run = activityRun('run-failed', 'failed');
  const gone = await openRecentRun(run, new TestApiError(404, 'raw not found'));
  assert.equal(walk(gone.failed, 'ErrorBlock').length, 0);
  assert.equal(textOf(gone.failed.children.at(-1)), 'shown:404');
  assert.equal(textOf(gone.failed).includes('raw not found'), false);

  const broken = await openRecentRun(run, new TestApiError(500, 'raw server error'));
  const block = walk(broken.failed, 'ErrorBlock')[0];
  assert.equal(block.props.message, 'shown:500');
  block.props.onRetry();
  assert.equal(broken.requests.length, 2);
});

test('recent runs are keyed by run and write no fallback text beside a reason key', () => {
  const recent = findSoleNode(
    activitySource,
    'ScheduledPrefillRecentRun element',
    (node) =>
      ts.isJsxSelfClosingElement(node) &&
      node.tagName.getText(activitySource) === 'ScheduledPrefillRecentRun'
  );
  assert.match(recent.attributes.getText(activitySource), /key=\{prefillRunKey\(run\)\}/);
  const body = getComponent(activitySource, 'ScheduledPrefillRecentRun').getText(activitySource);
  for (const line of body.split('\n').filter((text) => text.includes('reasonKey')))
    assert.doesNotMatch(line, /\?\?|\|\|/, line.trim());
  assert.doesNotMatch(body, /error\.message|Error\.message/);
});

test('feature owner keeps actual container and challenge subscriptions balanced across dialogs', async () => {
  for (const source of [
    detailSource,
    configModalSource,
    containerModalSource,
    activitySource,
    sharedSource
  ]) {
    let owners = 0;
    const visit = (node) => {
      if (
        ts.isCallExpression(node) &&
        node.expression.getText(source) === 'useScheduledPrefillContainers'
      )
        owners++;
      ts.forEachChild(node, visit);
    };
    visit(source);
    assert.equal(owners, source === detailSource ? 1 : 0, source.fileName);
  }
  const runtime = hooks(),
    listeners = new Map(),
    changes = [];
  const t = (key) => key;
  const on = (event, handler) => {
    if (!listeners.has(event)) listeners.set(event, new Set());
    listeners.get(event).add(handler);
    changes.push(['on', event, handler]);
  };
  const off = (event, handler) => {
    assert.equal(listeners.get(event)?.delete(handler), true);
    changes.push(['off', event, handler]);
  };
  const useSignalR = () => ({ on, off, isConnected: true });
  const serviceIds = ['Steam', 'Epic', 'Xbox', 'BattleNet', 'Riot'];
  const getPersistentServiceId = (key) => serviceIds[order.indexOf(key)];
  const common = {
    ...runtime,
    useTranslation: () => ({ t }),
    useSignalR,
    useReconnectRefetch: () => undefined,
    useNewestRead: newestReadOn(runtime)
  };
  const containerEvents = serviceIds.map((service) => service + 'DaemonSessionUpdated');
  const containerSignalR = component(
    containerSignalRSource,
    'usePersistentPrefillContainerSignalR',
    {
      ...common,
      useRefreshRate: () => ({ getRefreshInterval: () => 500 }),
      useRefreshThrottle: component(refreshThrottleSource, 'useRefreshThrottle', {
        ...common,
        MIN_REFRESH_INTERVAL_MS: 500
      }),
      PERSISTENT_PREFILL_CONTAINER_SIGNALR_EVENTS: containerEvents
    }
  );
  const challengeSignalR = component(challengeSignalRSource, 'usePersistentLoginChallengeSignalR', {
    ...common,
    LOGIN_REQUIRED_SERVICE_IDS: ['Steam', 'Epic', 'Xbox'],
    getPersistentPrefillCredentialChallengeEvent: (service) => service + 'CredentialChallenge',
    getPersistentPrefillAuthStateChangedEvent: (service) => service + 'AuthStateChanged',
    getPersistentPrefillSessionUpdatedEvent: (service) => service + 'LoginSessionUpdated',
    handleLoginChallenge: () => undefined,
    handleLoginAuthState: () => undefined,
    handleLoginSession: () => undefined,
    notePersistentLoginSession: () => undefined
  });
  const bulkCalls = [];
  const ApiService = {
    getScheduledPrefillConfig: async () => configuration(),
    getScheduledPrefillSchedule: async () => [
      { ...record(), scheduleId: record().id, serviceId: 'Steam', nextRunUtc: null }
    ],
    getPersistentPrefillContainers: async () => [
      { service: 'Steam', sessionId: 'session', isRunning: true, isAuthenticated: false }
    ],
    getPersistentIntegrationLoginAvailability: async () => ({
      available: false,
      reason: 'not-signed-in'
    }),
    setScheduledPrefillSchedulesEnabled: async (enabled) => {
      bulkCalls.push(enabled);
      return configuration();
    }
  };
  const containers = component(containerSource, 'useScheduledPrefillContainers', {
    ...common,
    ApiService,
    useAuth: () => ({ authenticationEnabled: false, isLoading: false }),
    useSteamAuth: () => ({ revision: 0 }),
    getPersistentServiceId,
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    PERSISTENT_PREFILL_SERVICES: order.map((key) => ({
      key,
      service: getPersistentServiceId(key)
    })),
    hasActivePersistentLogin: () => false,
    isPersistentLoginDismissed: () => true,
    restorePersistentLoginClock: () => false,
    noteSavedLogin: () => undefined,
    persistentLoginMessages: () => ({}),
    resetPersistentLoginState: () => undefined,
    usePersistentLoginStoreVersion: () => undefined,
    usePersistentPrefillContainerSignalR: containerSignalR,
    usePersistentLoginChallengeSignalR: challengeSignalR,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message
  });
  let calls = 0;
  const render = component(detailSource, 'ScheduledPrefillScheduleDetail', {
    ...primitives,
    ...common,
    ApiService,
    getPersistentServiceId,
    useScheduledPrefillContainers: (activeService) => {
      calls++;
      return containers(activeService);
    },
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY: Object.fromEntries(
      serviceIds.map((service, index) => [service, order[index]])
    ),
    isScheduledPrefillAccountService: (key) => ['steam', 'epic', 'xbox'].includes(key),
    Tooltip: 'Tooltip',
    SCHEDULED_PREFILL_PLATFORM_UI: activityBindings.SCHEDULED_PREFILL_PLATFORM_UI,
    SCHEDULED_PREFILL_BUTTON_SIZE: 'md',
    ScheduledPrefillServiceRow: 'ServiceRow',
    ScheduledPrefillServiceScheduleRow: 'Row',
    ScheduledPrefillConfigModal: 'Editor',
    ScheduledPrefillContainerModal: 'Container',
    ScheduledPrefillActivityModal: 'Activity',
    ScheduledPrefillSharedSettingsModal: 'Settings',
    ConfirmationModal: 'ConfirmationModal',
    PersistentLoginHost: 'Login',
    useExitPresence: component(exitPresenceSource, 'useExitPresence', common),
    useHeldValue: component(heldValueSource, 'useHeldValue', common),
    MODAL_EXIT_MS,
    ErrorBlock: 'ErrorBlock',
    useErrorHandler: () => ({ notifyError: () => undefined }),
    getErrorMessage: (error) => error.message,
    isAbortError: () => false,
    useMinuteClock: Date.now
  });
  const props = {
    onRunNow: () => undefined,
    onRunService: () => undefined,
    isRunServicePending: () => false
  };
  let renders = 0;
  const draw = () => {
    renders++;
    return runtime.render(render, props);
  };
  draw();
  await flush();
  let tree = draw();
  const snapshot = () => [...listeners].map(([event, handlers]) => [event, handlers.size]);
  const baseline = snapshot();
  assert.equal(baseline.length, 20);
  assert.ok(baseline.every(([, count]) => count === 1));
  const registrations = changes.length;

  // The Add schedule menu renders before Actions in the toolbar, so find Actions by its name.
  const findActionsMenu = (node) =>
    walk(node, 'ActionMenu').find(
      (menu) => menu.props['aria-label'] === 'management.actions.menuLabel'
    );
  let globalMenu = findActionsMenu(tree);
  const globalGroups = globalMenu.children.filter((node) => node.props.role === 'group');
  const globalDividers = globalMenu.children.filter((node) => node.props.role === 'separator');
  assert.equal(globalMenu.props.id, globalMenu.props.trigger.props['aria-controls']);
  assert.equal(globalMenu.props['aria-label'], 'management.actions.menuLabel');
  assert.equal(globalMenu.props.trigger.props['aria-expanded'], false);
  assert.equal(globalMenu.props.trigger.props['aria-haspopup'], undefined);
  assert.equal(globalGroups.length, 2);
  for (const group of globalGroups)
    assert.equal(group.children[0].props.id, group.props['aria-labelledby']);
  assert.deepEqual(
    globalGroups.map((group) => textOf(group.children[0])),
    [`${baseKey}.actions.allServicesGroup`, `${baseKey}.bulkToggle.label`]
  );
  // View activity sits alone above the "All services" and "All schedules" groups.
  assert.equal(globalMenu.children[0].type, 'ActionMenuItem');
  assert.deepEqual(walk(globalMenu, 'ActionMenuItem').map(textOf), [
    `${baseKey}.actions.viewActivity`,
    `${baseKey}.actions.sharedSettings`,
    `${baseKey}.bulkToggle.enableAll`,
    `${baseKey}.bulkToggle.disableAll`
  ]);
  assert.equal(globalDividers.length, 2);
  assert.ok(globalDividers.every((divider) => divider.props['aria-orientation'] === 'horizontal'));
  assert.equal(
    textOf(walk(tree, 'Button').find((node) => node.props.color === 'run')),
    `${baseKey}.runAll`
  );

  const globalFocus = [];
  globalMenu.props.trigger.props.ref.current = { focus: () => globalFocus.push(true) };
  globalMenu.props.trigger.props.onClick();
  tree = draw();
  globalMenu = findActionsMenu(tree);
  assert.equal(globalMenu.props.trigger.props['aria-expanded'], true);
  let globalItems = walk(globalMenu, 'ActionMenuItem');
  globalItems[0].props.onClick();
  tree = draw();
  assert.equal(walk(tree, 'Activity')[0].props.opened, true);
  walk(tree, 'Activity')[0].props.onClose();
  tree = draw();

  globalMenu = findActionsMenu(tree);
  globalItems = walk(globalMenu, 'ActionMenuItem');
  globalItems[1].props.onClick();
  tree = draw();
  assert.equal(walk(tree, 'Settings')[0].props.opened, true);
  walk(tree, 'Settings')[0].props.onClose();
  tree = draw();

  globalMenu = findActionsMenu(tree);
  globalItems = walk(globalMenu, 'ActionMenuItem');
  globalItems[2].props.onClick();
  await flush();
  globalItems[3].props.onClick();
  await flush();
  assert.deepEqual(bulkCalls, [true, false]);
  assert.equal(globalFocus.length, 4);

  for (let index = 0; index < 3; index++) {
    walk(tree, 'Row')[0].props.onOpen('steam', record().id);
    tree = draw();
    assert.ok(walk(tree, 'Editor')[0].props.target);
    walk(tree, 'Editor')[0].props.onClose();
    tree = draw();
    walk(findActionsMenu(tree), 'ActionMenuItem')[0].props.onClick();
    tree = draw();
    assert.equal(walk(tree, 'Activity')[0].props.opened, true);
    walk(tree, 'Activity')[0].props.onClose();
    tree = draw();
    walk(tree, 'ServiceRow')[0].props.onOpen('steam');
    tree = draw();
    assert.equal(walk(tree, 'Container')[0].props.serviceKey, 'steam');
    walk(tree, 'Container')[0].props.onClose();
    tree = draw();
    assert.deepEqual(snapshot(), baseline);
  }
  assert.equal(calls, renders);
  assert.equal(changes.length, registrations);
  runtime.unmount();
  assert.ok([...listeners.values()].every((handlers) => handlers.size === 0));
  assert.equal(
    changes.filter(([action]) => action === 'on').length,
    changes.filter(([action]) => action === 'off').length
  );
});

test('a persistent session update from a validity save reloads the shown re-login date', async () => {
  const runtime = hooks(),
    listeners = new Map();
  const on = (event, handler) => {
    if (!listeners.has(event)) listeners.set(event, new Set());
    listeners.get(event).add(handler);
  };
  const off = (event, handler) => listeners.get(event)?.delete(handler);
  const serviceIds = ['Steam', 'Epic', 'Xbox', 'BattleNet', 'Riot'];
  const getPersistentServiceId = (key) => serviceIds[order.indexOf(key)];
  const common = {
    ...runtime,
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => ({ on, off, isConnected: true }),
    useReconnectRefetch: () => undefined,
    useNewestRead: newestReadOn(runtime)
  };
  let reloginDate = '2026-11-25T00:00:00Z';
  const containers = component(containerSource, 'useScheduledPrefillContainers', {
    ...common,
    ApiService: {
      getPersistentPrefillContainers: async () => [
        {
          service: 'Steam',
          sessionId: 'session',
          isRunning: true,
          isAuthenticated: true,
          authExpiresAtUtc: reloginDate
        }
      ],
      getPersistentIntegrationLoginAvailability: async () => ({
        available: false,
        reason: 'not-signed-in'
      })
    },
    useAuth: () => ({ authenticationEnabled: false, isLoading: false }),
    useSteamAuth: () => ({ revision: 0 }),
    getPersistentServiceId,
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    PERSISTENT_PREFILL_SERVICES: order.map((key) => ({
      key,
      service: getPersistentServiceId(key)
    })),
    hasActivePersistentLogin: () => false,
    isPersistentLoginDismissed: () => true,
    ...NO_LOGIN_STORE,
    restorePersistentLoginClock: () => false,
    noteSavedLogin: () => undefined,
    persistentLoginMessages: () => ({}),
    resetPersistentLoginState: () => undefined,
    usePersistentLoginStoreVersion: () => undefined,
    usePersistentPrefillContainerSignalR: component(
      containerSignalRSource,
      'usePersistentPrefillContainerSignalR',
      {
        ...common,
        useRefreshRate: () => ({ getRefreshInterval: () => 500 }),
        useRefreshThrottle: component(refreshThrottleSource, 'useRefreshThrottle', {
          ...common,
          MIN_REFRESH_INTERVAL_MS: 500
        }),
        PERSISTENT_PREFILL_CONTAINER_SIGNALR_EVENTS: ['DaemonSessionUpdated']
      }
    ),
    usePersistentLoginChallengeSignalR: () => undefined,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message
  });
  const draw = () => runtime.render(() => containers(null), {});
  draw();
  await flush();
  assert.equal(draw().containersByServiceKey.get('steam').authExpiresAtUtc, '2026-11-25T00:00:00Z');

  reloginDate = '2026-11-08T00:00:00Z';
  for (const handler of listeners.get('DaemonSessionUpdated'))
    handler({ sessionId: 'session', isPersistent: true, expiresAt: reloginDate });
  await flush();

  assert.equal(draw().containersByServiceKey.get('steam').authExpiresAtUtc, '2026-11-08T00:00:00Z');
  runtime.unmount();
});

test('Actions delegates Escape to useAnchoredPanel and restores focus to its trigger', () => {
  const anchoredCall = findSoleNode(
    actionMenuSource,
    'ActionMenu useAnchoredPanel call',
    (node) =>
      ts.isCallExpression(node) && node.expression.getText(actionMenuSource) === 'useAnchoredPanel'
  );
  const anchoredArgument = anchoredCall.arguments[0];
  assert.ok(ts.isObjectLiteralExpression(anchoredArgument));
  const escaped = anchoredArgument.properties.find(
    (property) => property.name?.getText(actionMenuSource) === 'onEscape'
  );
  assert.ok(escaped, 'ActionMenu supplies onEscape to useAnchoredPanel');
  assert.equal(escaped.initializer.getText(actionMenuSource), 'focusTrigger');
  assert.equal(
    actionMenuSource.text.includes("addEventListener('keydown'"),
    false,
    'ActionMenu must not keep a duplicate document keydown listener'
  );
});

test('Actions Tab traverses nested native-button groups and exits without stranding focus', () => {
  const triggerHandler = findSoleNode(
    actionMenuSource,
    'ActionMenu trigger Tab handler',
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(actionMenuSource) === 'handleTriggerKeyDown' &&
      node.initializer !== undefined &&
      ts.isArrowFunction(node.initializer)
  ).initializer.getText(actionMenuSource);
  const menuHandler = findSoleNode(
    actionMenuSource,
    'ActionMenu item Tab handler',
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(actionMenuSource) === 'handleMenuKeyDown' &&
      node.initializer !== undefined &&
      ts.isArrowFunction(node.initializer)
  ).initializer.getText(actionMenuSource);
  const firstItem = {
    offsetParent: {},
    focusCalls: 0,
    focus() {
      this.focusCalls += 1;
    }
  };
  const middleItem = { offsetParent: {}, focus: () => undefined };
  const lastItem = { offsetParent: {}, focus: () => undefined };
  const groupLabel = { offsetParent: {}, role: undefined };
  const divider = { offsetParent: {}, role: 'separator' };
  const menuRoot = {
    groups: [{ children: [groupLabel, firstItem, middleItem] }, { children: [divider, lastItem] }],
    querySelectorAll: (selector) => {
      assert.match(selector, /button:not\(\[disabled\]\)/);
      return [firstItem, middleItem, lastItem];
    }
  };
  assert.deepEqual(getFocusable(menuRoot), [firstItem, middleItem, lastItem]);
  const entered = [];
  const triggerClosed = [];
  const handleTriggerKeyDown = bindLifted(triggerHandler, {
    isOpen: true,
    dropdownRef: { current: menuRoot },
    getFocusable,
    onClose: () => triggerClosed.push(true)
  });

  handleTriggerKeyDown({
    key: 'Tab',
    shiftKey: false,
    preventDefault: () => entered.push('prevent'),
    stopPropagation: () => entered.push('stop')
  });
  assert.deepEqual(entered, ['prevent', 'stop']);
  assert.equal(firstItem.focusCalls, 1, 'Tab enters the first enabled item');

  const reverse = [];
  handleTriggerKeyDown({
    key: 'Tab',
    shiftKey: true,
    preventDefault: () => reverse.push('prevent'),
    stopPropagation: () => reverse.push('stop')
  });
  assert.deepEqual(reverse, [], 'Shift+Tab keeps native reverse traversal');
  assert.deepEqual(triggerClosed, [true], 'Shift+Tab closes the open menu');
  assert.match(
    actionMenuSource.text,
    /import \{ getFocusable \} from '@utils\/focus';/,
    'Actions uses the shared focus query'
  );

  const closed = [];
  const triggerFocus = [];
  const nextFocus = [];
  const handleMenuKeyDown = bindLifted(menuHandler, {
    dropdownRef: { current: menuRoot },
    getFocusable,
    onClose: () => closed.push(true),
    focusTrigger: () => triggerFocus.push(true),
    focusNextAfterTrigger: () => nextFocus.push(true)
  });
  const shifted = [];
  handleMenuKeyDown({
    key: 'Tab',
    shiftKey: true,
    target: firstItem,
    preventDefault: () => shifted.push('prevent'),
    stopPropagation: () => shifted.push('stop')
  });
  assert.deepEqual(shifted, ['prevent', 'stop']);
  assert.deepEqual(closed, [true]);
  assert.deepEqual(triggerFocus, [true]);

  const forward = [];
  handleMenuKeyDown({
    key: 'Tab',
    shiftKey: false,
    target: lastItem,
    preventDefault: () => forward.push('prevent'),
    stopPropagation: () => forward.push('stop')
  });
  assert.deepEqual(forward, ['prevent', 'stop']);
  assert.deepEqual(closed, [true, true]);
  assert.deepEqual(nextFocus, [true]);

  const middle = [];
  handleMenuKeyDown({
    key: 'Tab',
    shiftKey: false,
    target: middleItem,
    preventDefault: () => middle.push('prevent'),
    stopPropagation: () => middle.push('stop')
  });
  assert.deepEqual(middle, [], 'intermediate menu items retain native Tab order');
});

test('a signed-in container past its date tells the person to log out, then log in', () => {
  // The signed-in branch offers only Log out, and a Log in on a still signed-in container keeps the
  // date, so the hint has to send the person through Log out first.
  const hint = findSoleNode(
    persistentCardSource,
    'past-date hint',
    (node) =>
      ts.isCallExpression(node) &&
      node.arguments[0]?.getText(persistentCardSource) === "'prefill.persistent.needsRelogin'"
  );
  let branch = hint.parent;
  while (branch && !ts.isJsxFragment(branch)) branch = branch.parent;
  assert.ok(branch, 'the hint sits in the signed-in branch');
  assert.match(branch.getText(persistentCardSource), /t\('prefill\.persistent\.logOut'\)/);
  assert.doesNotMatch(branch.getText(persistentCardSource), /onLogin\(/);

  assert.equal(en.prefill.persistent.logOut, 'Log out');
  assert.equal(zh.prefill.persistent.logOut, '退出登录');
  assert.equal(en.prefill.persistent.needsRelogin, 'Login expired. Log out, then log in again.');
  assert.equal(zh.prefill.persistent.needsRelogin, '登录已过期。请先退出登录，再重新登录。');
});

test('scheduled prefill status facts render shared status words for containers while keeping Checking for accounts', () => {
  const platformUiPath =
    'src/components/features/management/schedules/scheduled-prefill/scheduledPrefillPlatformUi.ts';
  const statusFact = bindLifted(liftConstArrow(platformUiPath, 'getScheduledPrefillStatusFact'), {
    VARIANT_BY_STATUS
  });
  for (const [lang, locale] of [
    ['en', en],
    ['zh', zh]
  ]) {
    const t = appTranslator.getFixedT(lang);
    assert.equal(
      statusFact('checking', undefined, t, 'container').label,
      locale.management.schedules.services.scheduledPrefill.config.serviceStatus.checking,
      `${lang}: container checking`
    );
    assert.equal(
      statusFact('checking', undefined, t, 'account').label,
      locale.management.schedules.services.scheduledPrefill.config.serviceStatus.checking,
      `${lang}: account checking`
    );
    assert.equal(
      statusFact('starting', undefined, t, 'container').label,
      locale.status.words.running,
      `${lang}: container starting`
    );
    assert.equal(
      statusFact('stopping', undefined, t, 'container').label,
      locale.status.words.canceling,
      `${lang}: container stopping`
    );
    assert.equal(
      statusFact('stopped', undefined, t, 'container').label,
      locale.prefill.persistent.stopped,
      `${lang}: container stopped`
    );
    assert.equal(
      statusFact('running', undefined, t, 'container').label,
      locale.status.words.running,
      `${lang}: container running`
    );
  }
});
