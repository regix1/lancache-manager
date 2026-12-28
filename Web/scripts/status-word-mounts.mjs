import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { renderToStaticMarkup } from 'react-dom/server';
import * as jsxRuntime from 'react/jsx-runtime';
import ts from 'typescript';
import {
  appTranslator,
  bindLifted,
  compileToUrl,
  compileTree,
  findSoleNode,
  locales,
  moduleUrl,
  parseSource,
  transpile
} from './transpile-module.mjs';

export const stripSource = parseSource(
  'src/components/common/CondensedNotificationStrip.tsx',
  ts.ScriptKind.TSX
);
export const itemSource = parseSource(
  'src/components/common/UnifiedNotificationItem.tsx',
  ts.ScriptKind.TSX
);
const exitSource = parseSource('src/hooks/useExitPresence.ts');
const cancelSource = parseSource('src/components/common/notificationCancel.ts');
const historyComponentPath = 'src/components/features/management/schedules/ScheduleHistory.tsx';

export const initializer = (source, symbol) =>
  findSoleNode(
    source,
    symbol,
    (node) =>
      ts.isVariableDeclaration(node) &&
      ts.isIdentifier(node.name) &&
      ts.idText(node.name) === symbol
  ).initializer.getText(source);

const exitFunction = findSoleNode(
  exitSource,
  'useExitPresence',
  (node) =>
    ts.isFunctionDeclaration(node) &&
    node.name !== undefined &&
    ts.idText(node.name) === 'useExitPresence'
)
  .getText(exitSource)
  .replace(/^export\s+/, '');

// Commits settle layout work; passive work is deliberately a separate observable phase.
export const mount = (source, name, extra = {}) => {
  const slots = [];
  const passive = new Map();
  const layout = new Map();
  const timers = new Map();
  let cursor = 0;
  let dirty = false;
  let tree;
  let props = {};
  let now = 0;
  let nextTimer = 0;
  const equal = (a, b) =>
    a !== undefined &&
    b !== undefined &&
    a.length === b.length &&
    a.every((value, index) => Object.is(value, b[index]));
  const useState = (initial) => {
    const index = cursor++;
    slots[index] ??= { value: typeof initial === 'function' ? initial() : initial };
    return [
      slots[index].value,
      (update) => {
        const value = typeof update === 'function' ? update(slots[index].value) : update;
        if (!Object.is(value, slots[index].value)) {
          slots[index].value = value;
          dirty = true;
        }
      }
    ];
  };
  const useRef = (initial) => {
    const index = cursor++;
    slots[index] ??= { current: initial };
    return slots[index];
  };
  const effect = (queue) => (setup, deps) => {
    const index = cursor++;
    const slot = (slots[index] ??= {});
    if (!equal(slot.deps, deps)) {
      slot.deps = deps;
      queue.set(index, setup);
    }
  };
  const useCallback = (callback, deps) => {
    const index = cursor++;
    const slot = (slots[index] ??= {});
    if (!equal(slot.deps, deps)) Object.assign(slot, { deps, callback });
    return slot.callback;
  };
  const target = () => {
    const listeners = new Map();
    return {
      listeners,
      addEventListener: (eventType, callback) => {
        if (!listeners.has(eventType)) listeners.set(eventType, new Set());
        listeners.get(eventType).add(callback);
      },
      removeEventListener: (eventType, callback) => listeners.get(eventType)?.delete(callback),
      dispatch: (eventType, event) =>
        [...(listeners.get(eventType) ?? [])].forEach((callback) => callback(event))
    };
  };
  const setTimeout = (callback, delay) => {
    const id = ++nextTimer;
    timers.set(id, { callback, due: now + delay });
    return id;
  };
  const clearTimeout = (id) => timers.delete(id);
  const setInterval = (callback, delay) => {
    const id = setTimeout(callback, delay);
    timers.get(id).interval = delay;
    return id;
  };
  const window = {
    ...target(),
    setTimeout,
    clearTimeout,
    setInterval,
    clearInterval: clearTimeout
  };
  const document = { ...target(), documentElement: target(), visibilityState: 'visible' };
  class Node {
    constructor(parent = null) {
      this.parent = parent;
    }
    contains(node) {
      for (let current = node; current; current = current.parent) if (current === this) return true;
      return false;
    }
  }
  const host = new Node();
  host.hovered = false;
  host.matches = () => host.hovered;
  const trigger = new Node(host);
  const action = new Node(host);
  const outside = new Node();
  document.body = outside;
  document.activeElement = outside;
  document.hit = outside;
  document.elementFromPoint = () => document.hit;
  trigger.focusCalls = [];
  trigger.focus = (options) => {
    trigger.focusCalls.push(options);
    document.activeElement = trigger;
  };
  host.querySelector = () => trigger;
  const React = {
    createElement: (type, attributes, ...children) => {
      children = children.flat(Infinity);
      const keys = children.filter((child) => child?.key != null).map((child) => child.key);
      assert.equal(
        new Set(keys).size,
        keys.length,
        'sibling keys stay unique before layout effects'
      );
      return {
        type,
        key: attributes?.key ?? null,
        props: { ...attributes, children }
      };
    },
    useRef
  };
  const bindings = {
    React,
    useState,
    useRef,
    useCallback,
    useEffect: effect(passive),
    useLayoutEffect: effect(layout),
    window,
    document,
    setTimeout,
    clearTimeout,
    Node,
    Date: { now: () => now },
    ...extra
  };
  bindings.useExitPresence = bindLifted(exitFunction, bindings);
  const component = bindLifted(initializer(source, name), bindings, { jsx: ts.JsxEmit.React });
  const run = (queue) => {
    const pending = [...queue];
    queue.clear();
    for (const [index, setup] of pending) {
      slots[index].cleanup?.();
      slots[index].cleanup = setup();
    }
  };
  const commit = () => {
    let passes = 0;
    do {
      assert.ok(++passes < 30, 'layout updates settle');
      dirty = false;
      cursor = 0;
      tree = component(props);
      if (tree?.props.ref) tree.props.ref.current = host;
      run(layout);
    } while (dirty);
    return tree;
  };
  const flushPassive = () => {
    let passes = 0;
    while (passive.size || dirty) {
      assert.ok(++passes < 30, 'passive updates settle');
      run(passive);
      if (dirty) commit();
    }
    return tree;
  };
  return {
    get tree() {
      return tree;
    },
    window,
    document,
    timers,
    host,
    trigger,
    action,
    outside,
    render(next = props) {
      flushPassive();
      props = next;
      return commit();
    },
    event(callback) {
      flushPassive();
      callback();
      return commit();
    },
    flushPassive,
    advance(ms) {
      flushPassive();
      const end = now + ms;
      for (;;) {
        const next = [...timers].sort((a, b) => a[1].due - b[1].due || a[0] - b[0])[0];
        if (!next || next[1].due > end) break;
        now = next[1].due;
        if (next[1].interval) next[1].due += next[1].interval;
        else timers.delete(next[0]);
        next[1].callback();
        if (dirty) commit();
        flushPassive();
      }
      now = end;
      return tree;
    },
    dispose() {
      flushPassive();
      slots.forEach((slot) => slot.cleanup?.());
      passive.clear();
      layout.clear();
    }
  };
};

export const elements = (tree) =>
  !tree || typeof tree !== 'object'
    ? []
    : [tree, ...(tree.props?.children ?? []).flatMap(elements)];
export const button = (tree) => elements(tree).find((node) => node.type === 'button');
export const notice = (id = 'one') => ({
  id,
  type: 'game_detection',
  status: 'running',
  message: 'Detecting games',
  startedAt: new Date(0),
  progress: 10
});
export const segment = (key = 'one') => ({
  key,
  notification: notice(key),
  variant: 'success'
});

const { cancelUnreachable, isTerminalNotificationStatus: isTerminalStatus } = await import(
  await compileToUrl('../src/contexts/notifications/notificationStatus.ts')
);
export const isTerminalNotificationStatus = isTerminalStatus;
export const { STATUS_SURFACE_CLASSES, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);
export const getNotificationVariant = bindLifted(
  initializer(cancelSource, 'getNotificationVariant'),
  {
    VARIANT_BY_STATUS
  }
);
const CONDENSED_STATUS_LABEL_KEYS = bindLifted(
  `() => (${initializer(cancelSource, 'CONDENSED_STATUS_LABEL_KEYS')})`,
  {}
)();
export const forceStopFor = (CANCEL_CONFIG_BY_TYPE) =>
  bindLifted(initializer(cancelSource, 'willForceStop'), { CANCEL_CONFIG_BY_TYPE });

export const jsx = { jsx: ts.JsxEmit.React };
export const h = {
  createElement: (type, attributes, ...children) => ({
    type,
    key: attributes?.key ?? null,
    props: { ...attributes, children: children.flat(Infinity) }
  }),
  Fragment: 'Fragment'
};

export const makeStrip = (canHover = false, bindings = {}) => {
  const preference = { reduced: false };
  const constants = Object.fromEntries(
    ['PANEL_EXIT_MS', 'LINE_EXIT_MS', 'SEG_EXIT_MS', 'HOVER_OPEN_DELAY_MS'].map((name) => [
      name,
      bindLifted(`() => (${initializer(stripSource, name)})`, {})()
    ])
  );
  const t = (key) => key;
  const runner = mount(stripSource, 'CondensedNotificationStrip', {
    ...constants,
    CONDENSED_STATUS_LABEL_KEYS,
    useTranslation: () => ({ t }),
    useMediaQuery: () => preference.reduced,
    StripSegment: 'StripSegment',
    ...bindings
  });
  const props = {
    segments: [segment()],
    canHover,
    children: 'cards'
  };
  return Object.assign(runner, {
    preference,
    props,
    start() {
      return runner.render(props);
    },
    toggle(detail = 1) {
      return runner.event(() =>
        button(runner.tree).props.onClick({
          detail,
          target: runner.trigger,
          currentTarget: runner.trigger
        })
      );
    },
    focus(next) {
      return runner.event(() => {
        const previous = runner.document.activeElement;
        runner.document.activeElement = next;
        if (runner.host.contains(previous))
          runner.tree?.props.onBlur?.({
            target: previous,
            currentTarget: runner.host,
            relatedTarget: next
          });
      });
    },
    key(key, target = runner.document.activeElement) {
      return runner.event(() =>
        runner.document.dispatch('keydown', { key, target, currentTarget: runner.document })
      );
    },
    pointer(target = runner.outside) {
      return runner.event(() => runner.document.dispatch('pointerdown', { target }));
    },
    enter(pointerMoved = true) {
      return runner.event(() => {
        runner.host.hovered = true;
        runner.document.hit = runner.trigger;
        runner.tree.props.onMouseEnter?.();
        if (pointerMoved)
          runner.document.dispatch('pointermove', {
            clientX: 2,
            clientY: 3,
            target: runner.trigger
          });
      });
    },
    /** A pointer move landing on `target`, with no mouseleave (a panel shrank under it). */
    move(target) {
      return runner.event(() => {
        runner.host.hovered = runner.host.contains(target);
        runner.document.hit = target;
        runner.document.dispatch('pointermove', { clientX: 2, clientY: 90, target });
      });
    },
    leave(documentBoundary = false) {
      return runner.event(() => {
        runner.host.hovered = false;
        runner.document.hit = runner.outside;
        if (documentBoundary) runner.document.documentElement.dispatch('mouseleave', {});
        else runner.tree.props.onMouseLeave();
      });
    },
    segments(segments) {
      props.segments = segments;
      return runner.render(props);
    },
    reduced(value) {
      return runner.event(() => {
        preference.reduced = value;
      });
    }
  });
};

const [displayNames, rowToggles, loadedPlatformConstants, loadedNotificationConstants] =
  await Promise.all(
    [
      '../src/utils/serviceDisplayName.ts',
      '../src/utils/rowToggle.ts',
      '../src/components/features/management/schedules/scheduled-prefill/constants.ts',
      '../src/contexts/notifications/constants.ts'
    ].map(
      async (modulePath) =>
        import(
          await compileToUrl(modulePath, {
            '@components/features/prefill/hooks/prefillConstants': await compileToUrl(
              '../src/components/features/prefill/hooks/prefillConstants.ts'
            )
          })
        )
    )
  );
export const platformConstants = loadedPlatformConstants;
export const notificationConstants = loadedNotificationConstants;

export const titleKeys = await import(
  await compileToUrl('../src/contexts/notifications/notificationTitleKeys.ts', {
    './constants': await compileToUrl('../src/contexts/notifications/constants.ts')
  })
);
export const { NOTIFICATION_TITLE_KEYS } = titleKeys;
const { formatServiceLabel } = displayNames;

const ICONS = ['CheckCircle', 'AlertCircle', 'X', 'XCircle', 'Info', 'Clock', 'MinusCircle'];
export const STATUS_ICONS = new Set([...ICONS.filter((icon) => icon !== 'X'), 'LoadingSpinner']);
const iconBindings = Object.fromEntries(ICONS.map((icon) => [icon, icon]));
export const spinnerSizes = bindLifted(
  `() => (${initializer(parseSource('src/components/common/LoadingSpinner.tsx', ts.ScriptKind.TSX), 'sizeClasses')})`,
  {}
)();
const liftItemPart = (name, bindings) =>
  bindLifted(initializer(itemSource, name), { React: h, ...bindings }, jsx);

/** Everything the card reads from its module, except React and its own state. */
export const itemBindings = (cancelConfig, extraBindings = {}) => ({
  useTranslation: () => ({
    t: (key, values) => (values ? `${key}:${JSON.stringify(values)}` : key)
  }),
  useAuth: () => ({ isAdmin: true, sessionType: 'admin' }),
  useActiveExpiry: (expiresAt, active = true) =>
    active && expiresAt && Date.parse(expiresAt) > Date.now() ? expiresAt : null,
  useFormattedDateTime: (value) => (value ? String(value) : ''),
  formatServiceLabel,
  formatBytes: (bytes) => `${bytes} B`,
  Tooltip: 'Tooltip',
  Badge: 'Badge',
  Button: 'Button',
  LoadingSpinner: 'LoadingSpinner',
  ...iconBindings,
  cancelUnreachable,
  isTerminalNotificationStatus,
  NOTIFICATION_TITLE_KEYS,
  CANCEL_CONFIG_BY_TYPE: cancelConfig,
  CONDENSED_STATUS_LABEL_KEYS,
  getNotificationVariant,
  willForceStop: forceStopFor(cancelConfig),
  APP_EVENTS: { NAVIGATE_TO_TAB: 'navigate-to-tab' },
  requestRemoveJump: () => undefined,
  storage: { setItem: () => undefined },
  getNotificationIcon: liftItemPart('getNotificationIcon', {
    ...iconBindings,
    LoadingSpinner: 'LoadingSpinner'
  }),
  renderCompletionDetails: liftItemPart('renderCompletionDetails', { formatCount: String }),
  renderProgressBar: liftItemPart('renderProgressBar', {}),
  useNotificationAnnouncement: () => '',
  FORCE_KILL_TOOLTIP_KEY: 'common.notifications.forceKillOperation',
  ...extraBindings
});

export const renderItem = (
  notification,
  isAnimatingOut = false,
  connectionLost = false,
  onCancel,
  onRetryRepair,
  cancelConfig = {},
  extraBindings = {}
) =>
  bindLifted(
    findSoleNode(
      itemSource,
      'UnifiedNotificationItem function',
      (node) =>
        ts.isFunctionExpression(node) &&
        node.name !== undefined &&
        ts.idText(node.name) === 'UnifiedNotificationItem'
    ).getText(itemSource),
    {
      React: h,
      useState: (initial) => [initial, () => undefined],
      ...itemBindings(cancelConfig, extraBindings)
    },
    jsx
  )({
    notification,
    onDismiss: () => undefined,
    onCancel,
    onRetryRepair,
    isAnimatingOut,
    connectionLost
  });

export const textOf = (node) =>
  typeof node === 'string' || typeof node === 'number'
    ? String(node)
    : node && typeof node === 'object'
      ? node.props.children.map(textOf).join('')
      : '';

const { formatWarningCounts } = await import(
  await compileTree('../src/utils/formatters.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

const { translateStageKeyMessage, translateRecoveryStage } = await import(
  await compileTree('../src/utils/stageKeyMessage.ts', {
    '@/i18n': moduleUrl(
      `const locale = ${JSON.stringify(locales.en)};
       const read = (key) => key.split('.').reduce((value, part) => value?.[part], locale);
       export default { t: (key) => read(key) ?? key, exists: (key) => typeof read(key) === 'string' };`
    )
  })
);

export const historyQuery = (overrides = {}) => ({
  page: 1,
  pageSize: 20,
  search: '',
  serviceKey: '',
  status: '',
  ...overrides
});

const makeHistoryComponent = (capture, language = 'en') => {
  const sourceFile = parseSource(historyComponentPath, ts.ScriptKind.TSX);
  let source = readFileSync(new URL(`../${historyComponentPath}`, import.meta.url), 'utf8');
  const imports = sourceFile.statements
    .filter((statement) => ts.isImportDeclaration(statement))
    .sort((left, right) => right.getStart(sourceFile) - left.getStart(sourceFile));
  for (const declaration of imports) {
    source = source.slice(0, declaration.getStart(sourceFile)) + source.slice(declaration.getEnd());
  }
  const compiled = transpile(source, ts.ModuleKind.CommonJS, { jsx: ts.JsxEmit.ReactJSX });
  const values = [];
  const refs = [];
  let stateIndex = 0;
  let refIndex = 0;
  const useState = (initial) => {
    const index = stateIndex++;
    if (!(index in values)) values[index] = typeof initial === 'function' ? initial() : initial;
    const setValue = (value) => {
      values[index] = typeof value === 'function' ? value(values[index]) : value;
    };
    return [values[index], setValue];
  };
  const useRef = (initial) => {
    const index = refIndex++;
    if (!(index in refs)) refs[index] = { current: initial };
    return refs[index];
  };
  const t = appTranslator.getFixedT(language);
  const stub = (tag, bucket) => (props) => {
    capture[bucket]?.push(props);
    return jsxRuntime.jsx(tag, { children: props.children });
  };
  const bindings = {
    useCallback: (callback) => callback,
    useEffect: () => undefined,
    useRef,
    useState,
    useTranslation: () => ({
      t,
      i18n: { exists: (key) => appTranslator.exists(key, { lng: language }) }
    }),
    AccordionSection: (props) => {
      capture.accordions.push(props);
      return jsxRuntime.jsx('section', { children: props.children });
    },
    Badge: stub('span', 'badges'),
    CollapsibleRegion: (props) =>
      props.open
        ? jsxRuntime.jsx('div', { className: props.contentClassName, children: props.children })
        : null,
    ErrorBlock: stub('div', 'errors'),
    EnhancedDropdown: stub('button', 'dropdowns'),
    EmptyState: (props) => {
      capture.emptyStates.push(props);
      return jsxRuntime.jsx('p', { children: props.title });
    },
    HeldHeight: stub('div'),
    LoadingState: stub('div', 'loaders'),
    Pagination: (props) => {
      capture.pagers.push(props);
      return jsxRuntime.jsx('nav', { children: props.currentPage });
    },
    SearchInput: (props) => {
      capture.searches.push(props);
      return jsxRuntime.jsx('input', { value: props.value, readOnly: true });
    },
    FormattedTimestamp: ({ timestamp }) => jsxRuntime.jsx('time', { children: timestamp }),
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useMockMode: () => ({ mockMode: false }),
    SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY:
      notificationConstants.SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY,
    scheduleTitleKey: titleKeys.scheduleTitleKey,
    useReconnectRefetch: () => undefined,
    ApiService: { getScheduleHistory: () => new Promise(() => undefined) },
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => String(error).startsWith('AbortError'),
    formatCount: (value) => value.toString(),
    formatWarningCounts,
    translateStageKeyMessage,
    translateRecoveryStage,
    rowToggleHandlers: (toggle) => {
      const handlers = rowToggles.rowToggleHandlers(toggle);
      capture.rows.push(handlers);
      return handlers;
    },
    formatServiceLabel: displayNames.formatServiceLabel,
    VARIANT_BY_STATUS: {
      completed: 'success',
      failed: 'danger',
      canceled: 'neutral',
      skipped: 'neutral',
      warning: 'warning'
    },
    SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY:
      platformConstants.SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY,
    SCHEDULE_HISTORY_PAGE_SIZE: 20
  };
  const module = { exports: {} };
  const bindingKeys = Object.keys(bindings);
  new Function('module', 'exports', 'require', ...bindingKeys, compiled)(
    module,
    module.exports,
    (specifier) => {
      if (specifier === 'react/jsx-runtime') return jsxRuntime;
      throw new Error(`Unexpected runtime import: ${specifier}`);
    },
    ...bindingKeys.map((key) => bindings[key])
  );
  return {
    values,
    refs,
    render() {
      stateIndex = 0;
      refIndex = 0;
      for (const items of Object.values(capture)) items.length = 0;
      return renderToStaticMarkup(jsxRuntime.jsx(module.exports.ScheduleHistory, {}));
    }
  };
};

export const renderHistory = (
  response,
  requestedQuery = historyQuery(),
  expanded = new Set(),
  language = 'en'
) => {
  const capture = {
    accordions: [],
    badges: [],
    dropdowns: [],
    emptyStates: [],
    errors: [],
    loaders: [],
    pagers: [],
    rows: [],
    searches: []
  };
  const component = makeHistoryComponent(capture, language);
  component.render();
  component.values[0] = true;
  component.values[1] = response;
  component.values[2] = requestedQuery;
  component.values[3] = true;
  component.values[5] = expanded;
  component.values[6] = requestedQuery;
  return { capture, component, html: component.render() };
};

const barSource = parseSource(
  'src/components/common/UniversalNotificationBar.tsx',
  ts.ScriptKind.TSX
);
const constantsSource = parseSource('src/contexts/notifications/constants.ts');

export const makeBar = (
  initial = [],
  displayModes = {},
  typeToServiceKey = {},
  {
    defaultMode = 'full',
    ready = true,
    isMobile = false,
    remove,
    hide,
    lost = false,
    closeOperation,
    retryRepair,
    cancelConfig = {},
    cancel,
    toasts = [],
    getErrorMessage = (error) => error.message,
    notifyToastError = (_action, message, error) => toasts.push([message, error.message])
  } = {}
) => {
  const context = {
    notifications: initial,
    removeNotification: remove ?? (() => assert.fail('rendering must not remove notifications')),
    hideNotification: hide ?? (() => assert.fail('rendering must not hide notifications')),
    updateNotification: () => assert.fail('rendering must not update notifications')
  };
  const runner = mount(barSource, 'UniversalNotificationBar', {
    useTranslation: () => ({ t: (key) => key }),
    useNotifications: () => context,
    useConnectionLost: () => lost,
    useAuth: () => ({ sessionType: 'admin' }),
    useMockMode: () => ({ mockMode: false }),
    themeService: { getDisableStickyNotificationsSync: () => false },
    useScheduleDisplayModes: () => ({ modes: displayModes, defaultMode, ready }),
    useMediaQuery: (query) => (query === '(max-width: 767px)' ? isMobile : false),
    APP_EVENTS: { STICKY_NOTIFICATIONS_CHANGE: 'sticky', NOTIFICATION_REMOVING: 'removing' },
    NOTIFICATION_ANIMATION_DURATION_MS: bindLifted(
      `() => (${initializer(constantsSource, 'NOTIFICATION_ANIMATION_DURATION_MS')})`,
      {}
    )(),
    CANCEL_CONFIG_BY_TYPE: cancelConfig,
    SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY: typeToServiceKey,
    MOBILE_FULL_CARD_CAP: bindLifted(
      `() => (${initializer(constantsSource, 'MOBILE_FULL_CARD_CAP')})`,
      {}
    )(),
    isTerminalNotificationStatus,
    platformDisplayModeKey: (service, platform) => `${service}:${platform}`,
    getNotificationVariant,
    willForceStop: forceStopFor(cancelConfig),
    handleCancel:
      cancel ??
      (() => {
        assert.fail('rendering must not cancel work');
      }),
    ApiService: {
      closeOperation: closeOperation ?? (() => assert.fail('this card closes nothing')),
      retryRepair: retryRepair ?? (() => assert.fail('this card retries nothing'))
    },
    ConfirmationModal: 'ConfirmationModal',
    NOTIFICATION_TITLE_KEYS,
    notifyToastError,
    getErrorMessage,
    i18n: { t: (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key) },
    CondensedNotificationStrip: 'CondensedNotificationStrip',
    UnifiedNotificationItem: 'UnifiedNotificationItem',
    CustomScrollbar: 'CustomScrollbar'
  });
  return Object.assign(runner, {
    setNotifications(notifications) {
      return runner.event(() => {
        context.notifications = notifications;
      });
    }
  });
};

export const applyUpdate = (notifications, id, updates) => {
  const index = notifications.findIndex((n) => n.id === id);
  if (index === -1) {
    return;
  }
  const current = notifications[index];
  notifications[index] = {
    ...current,
    ...(typeof updates === 'function' ? updates(current) : updates)
  };
};

export const loadCancel = async (nonce) => {
  const apiUrl = moduleUrl(`// ${nonce}
export let cancelImpl = () => Promise.resolve({});
export const setCancel = (fn) => {
  cancelImpl = fn;
};
export let forceKillImpl = () => Promise.resolve({});
export const setForceKill = (fn) => {
  forceKillImpl = fn;
};
export const sent = [];
const ApiService = {
  cancelOperation: (operationId) => {
    sent.push(operationId);
    return cancelImpl(operationId);
  },
  forceKillOperation: (operationId) => {
    sent.push(\`force:\${operationId}\`);
    return forceKillImpl(operationId);
  }
};
export default ApiService;`);

  const i18nUrl = moduleUrl(`// ${nonce}
export default { t: (key, values) => (values ? \`\${key} \${JSON.stringify(values)}\` : key) };`);

  // The real map, compiled from source rather than stubbed, so the variant assertions below run
  // the whole path a card is drawn from: status -> badge variant.
  const statusVariantUrl = await compileToUrl('../src/utils/statusVariant.ts');

  const notificationEntriesUrl = moduleUrl(`// ${nonce}
export const NOTIFICATION_REGISTRY = [
  { type: 'game_detection', cancelKind: 'serverOp', cancelTooltipKey: 'common.actions.cancel' },
  { type: 'log_rotation', cancelKind: 'serverOp', cancelTooltipKey: 'common.notifications.cancelOperationAria' },
  { type: 'prefill_login', cancelKind: 'serverOp', cancelTooltipKey: 'common.actions.cancel' },
  { type: 'bulk_removal', cancelKind: 'clientQueue', cancelTooltipKey: 'common.actions.cancel' }
];`);

  const constantsUrl = moduleUrl(`// ${nonce}
export const APP_EVENTS = { SHOW_TOAST: 'show-toast' };`);

  const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
    '@/i18n': i18nUrl,
    '@utils/constants': constantsUrl
  });
  const errorUrl = await compileToUrl('../src/utils/error.ts', {
    '@/i18n': i18nUrl,
    '../services/apiError': apiErrorUrl
  });
  const cancelUrl = await compileToUrl('../src/components/common/notificationCancel.ts', {
    '@services/api.service': apiUrl,
    '@services/apiError': apiErrorUrl,
    '@contexts/notifications/notificationStatus': await compileToUrl(
      '../src/contexts/notifications/notificationStatus.ts'
    ),
    '@utils/error': errorUrl,
    '../../i18n': i18nUrl,
    '@utils/statusVariant': statusVariantUrl,
    '@contexts/notifications/notificationRegistry': notificationEntriesUrl,
    '@contexts/notifications/notificationTitleKeys': await compileToUrl(
      '../src/contexts/notifications/notificationTitleKeys.ts',
      { './constants': await compileToUrl('../src/contexts/notifications/constants.ts') }
    ),
    '@utils/constants': constantsUrl
  });

  const toasts = [];
  globalThis.window = {
    dispatchEvent: (event) => {
      toasts.push({ type: event.type, detail: event.detail });
    }
  };

  return {
    cancel: await import(cancelUrl),
    api: await import(apiUrl),
    ApiError: (await import(apiErrorUrl)).ApiError,
    toasts
  };
};

export const runningCard = () => ({
  id: 'n1',
  type: 'game_detection',
  status: 'running',
  message: 'Detecting games',
  details: { operationId: 'op-1', operationIds: ['op-1'] }
});

export const driveCancel = async (cancel, notifications, card) => {
  const removed = [];
  await cancel.handleCancel(
    card,
    (id, updates) => applyUpdate(notifications, id, updates),
    (id) => removed.push(id),
    () => notifications
  );
  return removed;
};
