import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { hookStore, quietConsole } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountEvents } from './reset-readers.mjs';
import {
  bindLifted,
  compileToUrl,
  compileTree,
  declaredValue,
  findSoleNode,
  liftConstArrow,
  loadApi,
  make,
  moduleUrl,
  parseSource,
  transpile
} from './transpile-module.mjs';
import { ApiError, failedAttempt } from './failure-attempt.mjs';

const { isTimeoutError, isUnansweredError } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);
const { getDaysInMonth, getFirstDayOfMonth } = await import(
  await compileToUrl('../src/utils/calendar.ts')
);

/**
 * The event editor, its delete confirm and its date pickers, and the downloads list of an open
 * event, driven through the components that ship. Each component is compiled out of its file and
 * run against a small hook runtime, so a handler is called exactly as the dialog or the socket
 * would call it, and the next render shows what the user would see.
 */

const modalPath = 'src/components/features/events/EventModal.tsx';
const listPath = 'src/components/features/events/EventList.tsx';

const h = (type, props, ...children) =>
  typeof type === 'function'
    ? type({ ...props, children: children.flat(Infinity) })
    : {
        type,
        props: props ?? {},
        children: children.flat(Infinity).filter((child) => child != null && child !== false)
      };
const walk = (node, type) => [
  ...(node?.type === type ? [node] : []),
  ...(node?.children ?? []).flatMap((child) => walk(child, type))
];
const textOf = (node) =>
  typeof node === 'string' ? node : (node?.children ?? []).map(textOf).join('');

/** The component declared as `const <name> = ...` in `relativePath`, with its free names bound. */
const component = (relativePath, name, bindings) => {
  const source = parseSource(relativePath, ts.ScriptKind.TSX);
  const declaration = findSoleNode(
    source,
    `${name} component`,
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
  );
  const compiled = transpile(
    `const ${name} = ${declaration.initializer.getText(source)};`,
    ts.ModuleKind.CommonJS,
    { jsx: ts.JsxEmit.React, jsxFactory: 'h', jsxFragmentFactory: 'Fragment' }
  );
  return new Function(...Object.keys(bindings), 'h', 'Fragment', `${compiled}\nreturn ${name};`)(
    ...Object.values(bindings),
    h,
    'fragment'
  );
};

function hooks() {
  const { hooks: storeHooks, draw } = hookStore();
  return {
    ...storeHooks,
    render: (renderFn, props) => draw(() => renderFn(props))
  };
}

const settle = () => new Promise((resolve) => setImmediate(resolve));

const savedEvent = {
  id: 7,
  name: 'Winter LAN',
  startTimeUtc: '2030-01-10T10:00:00Z',
  endTimeUtc: '2030-01-10T18:00:00Z',
  colorIndex: 2,
  createdAtUtc: '2026-12-01T09:00:00.123456Z'
};

function createEditor({
  event = null,
  events = [],
  initialStart,
  createEvent,
  updateEvent,
  deleteEvent,
  getEvents
} = {}) {
  const runtime = hooks();
  const closed = [];
  const saved = [];
  const shippedChangedElsewhereAlert = make(
    'src/components/common/ChangedElsewhereAlert.tsx',
    'ChangedElsewhereAlert',
    {
      React: { createElement: h },
      Alert: 'Alert',
      Button: 'Button',
      useTranslation: () => ({ t: (key) => key })
    }
  );
  const render = component(modalPath, 'EventModal', {
    ...runtime,
    useTranslation: () => ({ t: (key) => key }),
    useEvents: () => ({
      events,
      createEvent: createEvent ?? (async () => undefined),
      updateEvent: updateEvent ?? (async () => ({ status: 'saved', saved: savedEvent })),
      deleteEvent: deleteEvent ?? (async () => undefined)
    }),
    ApiService: { getEvents: getEvents ?? (async () => []) },
    SAVE_TIMEOUT_MS: 30000,
    ownCreateIn: make('src/utils/ownCreate.ts', 'ownCreateIn', {}),
    isTimeoutError,
    isUnansweredError,
    useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', {
      ApiError,
      useRef: runtime.useRef,
      useState: runtime.useState
    }),
    ChangedElsewhereAlert: (alertProps) => ({
      type: 'ChangedElsewhereAlert',
      props: alertProps,
      children: [shippedChangedElsewhereAlert(alertProps)]
    }),
    useReaderClock: () => ({}),
    useTimeFilter: () => ({ setTimeRange: () => undefined, setSelectedEventIds: () => undefined }),
    formatTimestamp: (date) => String(date),
    getEventColorVar: (index) => `color-${index}`,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    failedAttempt,
    APP_EVENTS: {},
    COLOR_INDEXES: [1, 2],
    noAutofill: {},
    FormField: ({ children }) => children[0]({}),
    Modal: 'Modal',
    ModalScrollLayout: ({ children, actions }) => h('div', null, children, actions),
    ConfirmationModal: 'ConfirmationModal',
    DateTimePicker: 'DateTimePicker',
    Button: 'Button',
    Alert: 'Alert',
    CalendarDays: 'CalendarDays',
    Calendar: 'Calendar',
    Check: 'Check',
    Trash2: 'Trash2'
  });
  const props = {
    opened: true,
    event,
    initialStart,
    onClose: () => closed.push(true),
    onSave: () => saved.push(true)
  };
  let tree = runtime.render(render, props);
  const draw = () => {
    tree = runtime.render(render, props);
    return tree;
  };
  const button = (label) => walk(tree, 'Button').find((node) => textOf(node) === label);
  const pickerByTitle = (title) =>
    walk(tree, 'DateTimePicker').find((picker) => picker.props.title === title);
  return {
    closed,
    saved,
    draw,
    button,
    modal: () => walk(tree, 'Modal')[0],
    confirm: () => walk(tree, 'ConfirmationModal')[0],
    pickers: () => walk(tree, 'DateTimePicker'),
    alerts: () => walk(tree, 'Alert'),
    changedAlerts: () => walk(tree, 'ChangedElsewhereAlert'),
    nameValue: () => walk(tree, 'input')[0].props.value,
    descriptionValue: () => walk(tree, 'textarea')[0].props.value,
    startValue: () => pickerByTitle('events.modal.selectStartDateTime').props.value,
    endValue: () => pickerByTitle('events.modal.selectEndDateTime').props.value,
    colorValue: () =>
      walk(tree, 'button').findIndex((node) => node.props['aria-pressed'] === true) + 1,
    typeName: (value) => walk(tree, 'input')[0].props.onChange({ target: { value } }),
    typeDescription: (value) => walk(tree, 'textarea')[0].props.onChange({ target: { value } }),
    submit: () => walk(tree, 'form')[0].props.onSubmit({ preventDefault: () => undefined })
  };
}

test('a delete that succeeds closes the confirm and the editor together', async () => {
  const editor = createEditor({ event: savedEvent });
  editor.button('events.modal.actions.delete').props.onClick();
  editor.draw();
  assert.equal(editor.confirm().props.opened, true);

  await editor.confirm().props.onConfirm();
  editor.draw();

  assert.equal(editor.confirm().props.opened, false);
  assert.deepEqual(editor.saved, [true]);
});

test('a delete that fails keeps the confirm open with its error, and Confirm retries', async () => {
  let attempts = 0;
  const editor = createEditor({
    event: savedEvent,
    deleteEvent: async () => {
      attempts += 1;
      if (attempts === 1) throw new Error('server refused');
    }
  });
  editor.button('events.modal.actions.delete').props.onClick();
  editor.draw();

  await editor.confirm().props.onConfirm();
  editor.draw();

  const confirm = editor.confirm();
  assert.equal(confirm.props.opened, true);
  const [alert] = walk(confirm, 'Alert');
  assert.equal(alert.props.title, 'events.modal.errors.deleteFailed');
  assert.equal(textOf(alert), 'server refused');
  assert.deepEqual(editor.saved, []);

  await confirm.props.onConfirm();
  editor.draw();
  assert.equal(editor.confirm().props.opened, false);
  assert.deepEqual(editor.saved, [true]);
});

test('a day click starts the new event on that day', () => {
  const editor = createEditor({ initialStart: new Date(2031, 4, 20) });
  const fields = walk(editor.draw(), 'Button').filter((node) => walk(node, 'Calendar').length > 0);
  fields.forEach((field) => field.props.onClick());
  editor.draw();

  const valueOf = (title) =>
    editor.pickers().find((picker) => picker.props.title === title).props.value;
  const start = valueOf('events.modal.selectStartDateTime');
  const end = valueOf('events.modal.selectEndDateTime');
  assert.equal(start.getFullYear(), 2031);
  assert.equal(start.getMonth(), 4);
  assert.equal(start.getDate(), 20);
  assert.equal(end.getTime() - start.getTime(), 4 * 60 * 60 * 1000);
});

test('both date pickers stay rendered with opened false until their field is clicked', () => {
  const editor = createEditor();
  const closedPickers = editor.pickers();
  assert.equal(closedPickers.length, 2);
  assert.deepEqual(
    closedPickers.map((picker) => picker.props.opened),
    [false, false]
  );
  assert.deepEqual(
    closedPickers.map((picker) => picker.props.title),
    ['events.modal.selectStartDateTime', 'events.modal.selectEndDateTime']
  );

  const fields = walk(editor.draw(), 'Button').filter((node) => walk(node, 'Calendar').length > 0);
  fields[0].props.onClick();
  editor.draw();
  assert.deepEqual(
    editor.pickers().map((picker) => picker.props.opened),
    [true, false]
  );

  editor.pickers()[0].props.onClose();
  editor.draw();
  assert.deepEqual(
    editor.pickers().map((picker) => picker.props.opened),
    [false, false]
  );
});

/** The event the server stores when `editor` creates it. */
const createdFrom = (editor) => ({
  id: 8,
  name: editor.nameValue(),
  startTimeUtc: editor.startValue().toISOString(),
  endTimeUtc: editor.endValue().toISOString(),
  colorIndex: editor.colorValue()
});

test('Cancel stays enabled but leaves the editor open while a create runs', async () => {
  const held = deferred();
  const editor = createEditor({ createEvent: () => held.promise });
  editor.typeName('Spring LAN');
  editor.draw();
  editor.submit();
  editor.draw();

  const cancel = editor.button('actions.cancel');
  assert.notEqual(cancel.props.disabled, true);
  cancel.props.onClick();
  assert.deepEqual(editor.closed, []);

  held.resolve(createdFrom(editor));
  await settle();
  assert.deepEqual(editor.saved, [true]);
  assert.deepEqual(editor.closed, []);
});

test('Escape, a backdrop click and the X leave the editor open while a create runs', async () => {
  const held = deferred();
  const editor = createEditor({ createEvent: () => held.promise });
  editor.typeName('Spring LAN');
  editor.draw();
  editor.submit();
  editor.draw();

  // The dialog calls its onClose for Escape, for a backdrop click and for the X alike.
  for (const dismissal of ['escape', 'backdrop', 'close button']) {
    editor.modal().props.onClose();
    assert.deepEqual(editor.closed, [], `${dismissal} closed the editor during the create`);
  }

  held.resolve(createdFrom(editor));
  await settle();
  editor.draw();
  editor.modal().props.onClose();
  assert.deepEqual(editor.closed, [true]);
});

test('a failed save keeps its error on screen while the retry runs', async () => {
  const held = deferred();
  let attempts = 0;
  const editor = createEditor({
    createEvent: () => {
      attempts += 1;
      return attempts === 1 ? Promise.reject(new Error('server refused')) : held.promise;
    }
  });
  editor.typeName('Spring LAN');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(textOf(editor.alerts()[0]), 'server refused');

  editor.submit();
  editor.draw();
  assert.equal(textOf(editor.alerts()[0]), 'server refused');
  held.resolve(createdFrom(editor));
  await settle();
  assert.deepEqual(editor.saved, [true]);
});

test('Delete ignores a click while a save runs', () => {
  const held = deferred();
  const editor = createEditor({ event: savedEvent, updateEvent: () => held.promise });
  editor.submit();
  editor.draw();
  editor.button('events.modal.actions.delete').props.onClick();
  editor.draw();
  assert.equal(editor.confirm().props.opened, false);
  held.resolve();
});

test('View stats leaves neither the dialog nor the page while a save or a delete runs', async () => {
  const left = [];
  globalThis.window = { dispatchEvent: (event) => left.push(event) };
  try {
    for (const action of ['save', 'delete']) {
      left.length = 0;
      const held = deferred();
      const editor = createEditor({
        event: savedEvent,
        updateEvent: () => held.promise,
        deleteEvent: () => held.promise
      });
      // The link stands in the dialog's title, which is a prop and no child.
      const viewStats = () => walk(editor.modal().props.title, 'Button')[0].props.onClick();
      const running = action === 'save' ? editor.submit() : editor.confirm().props.onConfirm();
      editor.draw();
      viewStats();
      assert.deepEqual(editor.closed, [], `${action}: the dialog closed under the request`);
      assert.deepEqual(left, [], `${action}: the page changed under the request`);

      held.reject(new Error('server refused'));
      await running;
      editor.draw();
      viewStats();
      assert.deepEqual(editor.closed, [true], `${action}: the link stayed dead after the answer`);
      assert.equal(left.length, 1);
    }
  } finally {
    delete globalThis.window;
  }
});

const activeEvent = {
  id: 5,
  name: 'Live LAN',
  startTimeUtc: new Date(Date.now() - 60 * 60 * 1000).toISOString(),
  endTimeUtc: new Date(Date.now() + 60 * 60 * 1000).toISOString(),
  colorIndex: 1
};
const download = (id, patch = {}) => ({ id, service: 'steam', totalBytes: 10, ...patch });

const { nextFutureTimestamp } = await import(
  await compileToUrl('../src/utils/eventUtils.ts', {
    './timezone': moduleUrl('export const parseUtcDate = (value) => new Date(value);')
  })
);

function createList() {
  const runtime = hooks();
  const reads = [];
  const notices = [];
  const handlers = new Map();
  const signalR = {
    on: (name, handler) => handlers.set(name, handler),
    off: (name) => handlers.delete(name),
    isConnected: true
  };
  const render = component(listPath, 'EventList', {
    ...runtime,
    useTranslation: () => ({ t: (key) => key }),
    useReaderClock: () => ({}),
    useTimeFilter: () => ({ setTimeRange: () => undefined, setSelectedEventIds: () => undefined }),
    useMockMode: () => ({ mockMode: false }),
    useErrorHandler: () => ({ notifyError: (...args) => notices.push(args) }),
    useSignalR: () => signalR,
    useRefreshRate: () => ({ getRefreshInterval: () => 0 }),
    useRefreshThrottle: () => (run) => run(),
    useReconnectRefetch: () => undefined,
    useActiveExpiry: (expiresAt, active) => (active ? (expiresAt ?? null) : null),
    nextFutureTimestamp,
    parseUtcDate: (value) => new Date(value),
    DOWNLOAD_LIST_EVENTS: declaredValue(listPath, 'DOWNLOAD_LIST_EVENTS'),
    formatTimestamp: (value) => String(value),
    ApiService: {
      getEventDownloads: () => {
        const read = deferred();
        reads.push(read);
        return read.promise;
      }
    },
    MockDataService: {},
    APP_EVENTS: {},
    EventCard: 'EventCard',
    SectionHeader: 'SectionHeader',
    CalendarClock: 'CalendarClock',
    Zap: 'Zap',
    History: 'History'
  });
  const props = { events: [activeEvent], onEventClick: () => undefined };
  let tree = runtime.render(render, props);
  const draw = () => {
    tree = runtime.render(render, props);
    return tree;
  };
  return {
    reads,
    notices,
    draw,
    handlers,
    card: () => walk(tree, 'EventCard')[0]
  };
}

test('the newest read of an open event wins over an older read that ends later', async () => {
  const list = createList();
  list.card().props.onExpandClick(activeEvent.id);
  list.draw();
  list.handlers.get('EventUpdated')();
  list.draw();
  assert.equal(list.reads.length, 2);

  list.reads[1].resolve([download(2)]);
  await settle();
  list.draw();
  assert.deepEqual(
    list.card().props.cacheEntry.downloads.map((row) => row.id),
    [2]
  );

  list.reads[0].resolve([download(1)]);
  await settle();
  list.draw();
  assert.deepEqual(
    list.card().props.cacheEntry.downloads.map((row) => row.id),
    [2]
  );
});

test('a refetch of a loaded event keeps its rows instead of a spinner', async () => {
  const list = createList();
  list.card().props.onExpandClick(activeEvent.id);
  list.draw();
  list.reads[0].resolve([download(1)]);
  await settle();
  list.draw();

  list.handlers.get('DownloadsRefresh')();
  list.draw();
  const entry = list.card().props.cacheEntry;
  assert.equal(entry.loading, false);
  assert.deepEqual(
    entry.downloads.map((row) => row.id),
    [1]
  );
  assert.equal(list.card().props.isExpanded, true);

  list.reads[1].resolve([download(1), download(3)]);
  await settle();
  list.draw();
  assert.deepEqual(
    list.card().props.cacheEntry.downloads.map((row) => row.id),
    [1, 3]
  );
});

test('a failed refetch keeps the rows and the open row, and reports once', async () => {
  const list = createList();
  list.card().props.onExpandClick(activeEvent.id);
  list.draw();
  list.reads[0].resolve([download(1)]);
  await settle();
  list.draw();

  list.handlers.get('EventUpdated')();
  list.draw();
  list.reads[1].reject(new Error('offline'));
  await settle();
  list.draw();

  assert.equal(list.notices.length, 1);
  assert.equal(list.card().props.isExpanded, true);
  assert.deepEqual(
    list.card().props.cacheEntry.downloads.map((row) => row.id),
    [1]
  );
});

test('a failed first read closes the row', async () => {
  const list = createList();
  list.card().props.onExpandClick(activeEvent.id);
  list.draw();
  list.reads[0].reject(new Error('offline'));
  await settle();
  list.draw();

  assert.equal(list.notices.length, 1);
  assert.equal(list.card().props.isExpanded, false);
  assert.equal(list.card().props.cacheEntry, undefined);
});

test('a refused save stays open with the newer version, restores typed values, and resends with the new stamp', async () => {
  const opened = {
    id: 7,
    name: 'Winter LAN',
    description: 'Hall A',
    startTimeUtc: '2030-01-10T10:00:00Z',
    endTimeUtc: '2030-01-10T18:00:00Z',
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-02T09:00:00.123456Z'
  };
  const newer = {
    id: 7,
    name: 'Server LAN',
    description: 'Hall B',
    startTimeUtc: '2030-02-10T11:00:00Z',
    endTimeUtc: '2030-02-10T19:00:00Z',
    colorIndex: 2,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-03T09:00:00.654321Z'
  };
  const sends = [];
  const editor = createEditor({
    event: opened,
    updateEvent: async (id, request) => {
      sends.push({ id, data: request });
      return sends.length === 1
        ? { status: 'stale', current: newer }
        : {
            status: 'saved',
            saved: { ...opened, name: request.name, updatedAtUtc: '2026-12-04T09:00:00.111111Z' }
          };
    }
  });

  editor.typeName('Winter LAN 2027');
  editor.draw();
  await editor.submit();
  editor.draw();

  assert.equal(sends.length, 1);
  assert.equal(sends[0].data.expectedUpdatedAtUtc, '2026-12-02T09:00:00.123456Z');
  assert.deepEqual(editor.saved, []);
  assert.equal(editor.nameValue(), 'Server LAN');
  assert.equal(editor.descriptionValue(), 'Hall B');
  assert.equal(editor.startValue().toISOString(), new Date(newer.startTimeUtc).toISOString());
  assert.equal(editor.endValue().toISOString(), new Date(newer.endTimeUtc).toISOString());
  assert.equal(editor.colorValue(), 2);

  const alerts = editor.alerts();
  assert.equal(alerts.length, 1);
  const putBackButton = alerts[0].props.action;
  assert.equal(putBackButton.props.type, 'button');
  putBackButton.props.onClick();
  editor.draw();

  assert.equal(editor.alerts().length, 0);
  assert.equal(editor.nameValue(), 'Winter LAN 2027');
  assert.equal(editor.descriptionValue(), 'Hall A');
  assert.equal(editor.startValue().toISOString(), new Date(opened.startTimeUtc).toISOString());
  assert.equal(editor.endValue().toISOString(), new Date(opened.endTimeUtc).toISOString());
  assert.equal(editor.colorValue(), 1);

  await editor.submit();
  editor.draw();
  assert.equal(sends.length, 2);
  assert.equal(sends[1].data.expectedUpdatedAtUtc, '2026-12-03T09:00:00.654321Z');
  assert.deepEqual(editor.saved, [true]);
});

test('typing done while a refused save is in flight is restored by Put my changes back', async () => {
  const opened = {
    id: 7,
    name: 'Winter LAN',
    description: 'Hall A',
    startTimeUtc: '2030-01-10T10:00:00Z',
    endTimeUtc: '2030-01-10T18:00:00Z',
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-02T09:00:00.123456Z'
  };
  const newer = { ...opened, name: 'Server LAN', updatedAtUtc: '2026-12-03T09:00:00.654321Z' };
  const held = deferred();
  const editor = createEditor({ event: opened, updateEvent: () => held.promise });

  editor.typeName('Winter LAN 2027');
  editor.draw();
  const pending = editor.submit();
  editor.draw();
  editor.typeName('Winter LAN 2027 draft');
  editor.draw();

  held.resolve({ status: 'stale', current: newer });
  await pending;
  editor.draw();
  assert.equal(editor.nameValue(), 'Server LAN');

  editor.alerts()[0].props.action.props.onClick();
  editor.draw();
  assert.equal(editor.nameValue(), 'Winter LAN 2027 draft');
});

test('updateEvent updates events and activeEvents immediately when list reads fail', async () => {
  const todayStart = new Date();
  todayStart.setHours(0, 0, 0, 0);
  const initialEvent = {
    id: 7,
    name: 'Winter LAN',
    description: 'Hall A',
    startTimeUtc: todayStart.toISOString(),
    endTimeUtc: new Date(Date.now() + 4 * 60 * 60 * 1000).toISOString(),
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-02T09:00:00.123456Z'
  };
  const updatedEvent = {
    ...initialEvent,
    name: 'Winter LAN 2',
    updatedAtUtc: '2026-12-03T09:00:00.654321Z'
  };
  const sent = [];
  const page = mountEvents(() => ({
    ApiService: {
      getEvents: (...args) => page.held('getEvents')(...args),
      getActiveEvents: (...args) => page.held('getActiveEvents')(...args),
      updateEvent: async (id, request) => {
        sent.push({ id, data: request });
        return { status: 'saved', saved: updatedEvent };
      }
    }
  }));

  try {
    await page.settle();
    await page.answer([...page.reads], [initialEvent]);
    assert.deepEqual(
      page.drawOnce().events.map((item) => item.updatedAtUtc),
      [initialEvent.updatedAtUtc]
    );
    assert.deepEqual(
      page.drawOnce().activeEvents.map((item) => item.updatedAtUtc),
      [initialEvent.updatedAtUtc]
    );

    await quietConsole(async () => {
      const savePromise = page.drawOnce().updateEvent(7, {
        name: 'Winter LAN 2',
        description: 'Hall A',
        startTime: Math.floor(new Date(initialEvent.startTimeUtc).getTime() / 1000),
        endTime: Math.floor(new Date(initialEvent.endTimeUtc).getTime() / 1000),
        colorIndex: 1,
        expectedUpdatedAtUtc: initialEvent.updatedAtUtc
      });
      await settle();
      for (const read of [...page.reads]) {
        page.reads.splice(page.reads.indexOf(read), 1);
        read.reject(new Error('list read failed'));
      }
      const result = await savePromise;
      await page.settle();
      assert.deepEqual(result, { status: 'saved', saved: updatedEvent });
    });

    const value = page.drawOnce();
    assert.equal(value.events[0].updatedAtUtc, updatedEvent.updatedAtUtc);
    assert.equal(value.activeEvents[0].updatedAtUtc, updatedEvent.updatedAtUtc);

    const editor = createEditor({
      event: value.events[0],
      updateEvent: value.updateEvent
    });
    await quietConsole(async () => {
      const submitPromise = editor.submit();
      await settle();
      for (const read of [...page.reads]) {
        page.reads.splice(page.reads.indexOf(read), 1);
        read.reject(new Error('list read failed'));
      }
      await submitPromise;
    });
    assert.equal(sent[1].data.expectedUpdatedAtUtc, updatedEvent.updatedAtUtc);
  } finally {
    page.unmount();
  }
});

test('a lost answer is retried silently on the next save while Save stays loading', async () => {
  const opened = {
    id: 7,
    name: 'Winter LAN',
    description: 'Hall A',
    startTimeUtc: '2030-01-10T10:00:00Z',
    endTimeUtc: '2030-01-10T18:00:00Z',
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-02T09:00:00.123456Z'
  };
  const storedAfterLostAnswer = {
    ...opened,
    name: 'Winter LAN',
    updatedAtUtc: '2026-12-03T09:00:00.654321Z'
  };
  const heldRetry = deferred();
  const sends = [];
  const editor = createEditor({
    event: opened,
    updateEvent: (id, request) => {
      sends.push({ id, data: request });
      if (sends.length === 1) return Promise.reject(new Error('network lost'));
      if (sends.length === 2) {
        return Promise.resolve({ status: 'stale', current: storedAfterLostAnswer });
      }
      return heldRetry.promise;
    }
  });

  await editor.submit();
  editor.draw();
  assert.equal(sends.length, 1);

  editor.typeName('Second name');
  editor.draw();
  const secondClick = editor.submit();
  await settle();
  editor.draw();

  assert.equal(sends.length, 3);
  assert.equal(sends[1].data.expectedUpdatedAtUtc, opened.updatedAtUtc);
  assert.equal(sends[2].data.expectedUpdatedAtUtc, storedAfterLostAnswer.updatedAtUtc);
  assert.equal(sends[2].data.name, 'Second name');
  assert.equal(editor.changedAlerts().length, 0);
  assert.equal(editor.alerts().length, 1);
  assert.equal(textOf(editor.alerts()[0]), 'network lost');
  assert.equal(editor.button('events.modal.actions.saveChanges').props.loading, true);

  editor.submit();
  assert.equal(sends.length, 3);

  heldRetry.resolve({
    status: 'saved',
    saved: {
      ...storedAfterLostAnswer,
      name: 'Second name',
      updatedAtUtc: '2026-12-04T09:00:00.111111Z'
    }
  });
  await secondClick;
  editor.draw();
  assert.equal(editor.changedAlerts().length, 0);
  assert.deepEqual(editor.saved, [true]);
});

test('repeated refusals show a new box and increment the box key when Put my changes back is not pressed', async () => {
  const opened = {
    id: 7,
    name: 'Winter LAN',
    description: 'Hall A',
    startTimeUtc: '2030-01-10T10:00:00Z',
    endTimeUtc: '2030-01-10T18:00:00Z',
    colorIndex: 1,
    createdAtUtc: '2026-12-01T09:00:00.123456Z',
    updatedAtUtc: '2026-12-02T09:00:00.123456Z'
  };
  const versions = [
    { ...opened, name: 'Server 2', updatedAtUtc: '2026-12-03T09:00:00.000002Z' },
    { ...opened, name: 'Server 3', updatedAtUtc: '2026-12-03T09:00:00.000003Z' },
    { ...opened, name: 'Server 4', updatedAtUtc: '2026-12-03T09:00:00.000004Z' }
  ];
  let call = 0;
  const editor = createEditor({
    event: opened,
    updateEvent: async () => ({ status: 'stale', current: versions[call++] })
  });

  editor.typeName('My edit');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(editor.changedAlerts()[0].props.key, 1);

  editor.alerts()[0].props.action.props.onClick();
  editor.draw();
  assert.equal(editor.nameValue(), 'My edit');

  await editor.submit();
  editor.draw();
  assert.equal(editor.changedAlerts()[0].props.key, 1);
  assert.equal(editor.nameValue(), 'Server 3');

  await editor.submit();
  editor.draw();
  assert.equal(editor.changedAlerts()[0].props.key, 2);
  assert.equal(editor.nameValue(), 'Server 4');
});

test('a save after delete shows the error box with typed text preserved and no changed-elsewhere box', async () => {
  const editor = createEditor({
    event: savedEvent,
    updateEvent: async () => {
      throw new Error('not found');
    }
  });
  editor.typeName('Missing event');
  editor.draw();
  await editor.submit();
  editor.draw();

  assert.equal(editor.alerts().length, 1);
  assert.equal(editor.alerts()[0].props.title, 'events.modal.errors.saveFailed');
  assert.equal(textOf(editor.alerts()[0]), 'not found');
  assert.equal(editor.nameValue(), 'Missing event');
  assert.equal(editor.changedAlerts().length, 0);
});

test('an event without updatedAtUtc sends createdAtUtc as expectedUpdatedAtUtc', async () => {
  const sends = [];
  const editor = createEditor({
    event: savedEvent,
    updateEvent: async (id, request) => {
      sends.push({ id, data: request });
      return {
        status: 'saved',
        saved: { ...savedEvent, updatedAtUtc: '2026-12-03T09:00:00.654321Z' }
      };
    }
  });
  await editor.submit();
  assert.equal(sends.length, 1);
  assert.equal(sends[0].data.expectedUpdatedAtUtc, savedEvent.createdAtUtc);
});

test('ApiService.updateEvent returns stale for changed-elsewhere 409 and throws for other 409 codes', async () => {
  const ApiService = await loadApi('event-update-409');
  const originalFetch = globalThis.fetch;
  try {
    const newer = {
      ...savedEvent,
      name: 'Server LAN',
      updatedAtUtc: '2026-12-03T09:00:00.654321Z'
    };
    globalThis.fetch = async () =>
      new Response(JSON.stringify({ error: 'changed-elsewhere', current: newer }), {
        status: 409,
        headers: { 'Content-Type': 'application/json' }
      });
    const stale = await ApiService.updateEvent(7, {
      name: 'Winter LAN',
      startTime: 1894269600,
      endTime: 1894298400,
      colorIndex: 2,
      expectedUpdatedAtUtc: '2026-12-02T09:00:00.123456Z'
    });
    assert.deepEqual(stale, { status: 'stale', current: newer });

    globalThis.fetch = async () =>
      new Response(JSON.stringify({ error: 'other-conflict', current: newer }), {
        status: 409,
        headers: { 'Content-Type': 'application/json' }
      });
    await quietConsole(async () => {
      await assert.rejects(() =>
        ApiService.updateEvent(7, {
          name: 'Winter LAN',
          startTime: 1894269600,
          endTime: 1894298400,
          colorIndex: 2,
          expectedUpdatedAtUtc: '2026-12-02T09:00:00.123456Z'
        })
      );
    });
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test('two unnamed games of one service stay two rows, and one game stays one row', () => {
  const groupDownloadsByGame = bindLifted(liftConstArrow(listPath, 'groupDownloadsByGame'), {
    getServiceFilterKey: (service) => service,
    getGameDisplayName: (gameName, service, unknownLabel) => gameName ?? unknownLabel,
    formatDownloadTitle: (title) => title
  });

  const differentGames = groupDownloadsByGame(
    [download(1, { steamAppId: 440 }), download(2, { steamAppId: 570 })],
    'Unknown game'
  );
  assert.equal(differentGames.length, 2);

  const sameGame = groupDownloadsByGame(
    [download(1, { steamAppId: 440 }), download(2, { steamAppId: 440 })],
    'Unknown game'
  );
  assert.equal(sameGame.length, 1);
  assert.equal(sameGame[0].count, 2);
});

test('a later save that lands clears ChangedElsewhereAlert in an open editor', async () => {
  const newer = { ...savedEvent, name: 'Server LAN', updatedAtUtc: '2026-12-03T09:00:00Z' };
  let calls = 0;
  const editor = createEditor({
    event: savedEvent,
    updateEvent: async () => {
      calls += 1;
      return calls === 1 ? { status: 'stale', current: newer } : { status: 'saved', saved: newer };
    }
  });
  editor.typeName('Edited');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(editor.changedAlerts().length, 1);

  editor.typeName('Edited again');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(editor.changedAlerts().length, 0);
});

test('past-started event keeps its stored start on edit and through Put my changes back, while picked past starts are refused', async () => {
  const yesterday = new Date();
  yesterday.setDate(yesterday.getDate() - 1);
  yesterday.setHours(15, 0, 30, 0);
  const tomorrow = new Date();
  tomorrow.setDate(tomorrow.getDate() + 1);
  tomorrow.setHours(18, 0, 0, 0);
  const twoDaysAgo = new Date(yesterday);
  twoDaysAgo.setDate(twoDaysAgo.getDate() - 1);

  const startedEvent = {
    ...savedEvent,
    startTimeUtc: yesterday.toISOString(),
    endTimeUtc: tomorrow.toISOString()
  };
  const updates = [];
  const editor = createEditor({
    event: startedEvent,
    updateEvent: async (id, request) => {
      updates.push({ id, data: request });
      return { status: 'saved', saved: startedEvent };
    }
  });
  editor.typeName('Renamed');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(updates.length, 1);
  assert.equal(editor.alerts().length, 0);

  editor.pickers()[0].props.onChange(twoDaysAgo);
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(updates.length, 1);
  assert.equal(textOf(editor.alerts()[0]), 'events.modal.errors.startInPast');

  const movedForward = {
    ...startedEvent,
    startTimeUtc: tomorrow.toISOString(),
    endTimeUtc: new Date(tomorrow.getTime() + 4 * 60 * 60 * 1000).toISOString(),
    updatedAtUtc: '2026-12-03T09:00:00Z'
  };
  const refusalUpdates = [];
  let attempt = 0;
  const refusedEditor = createEditor({
    event: startedEvent,
    updateEvent: async (id, request) => {
      refusalUpdates.push({ id, data: request });
      attempt += 1;
      return attempt === 1
        ? { status: 'stale', current: movedForward }
        : { status: 'saved', saved: startedEvent };
    }
  });
  await refusedEditor.submit();
  refusedEditor.draw();
  refusedEditor.changedAlerts()[0].props.onPutBack();
  refusedEditor.draw();
  await refusedEditor.submit();
  refusedEditor.draw();
  assert.equal(refusalUpdates.length, 2);
  assert.equal(refusalUpdates[1].data.startTime, Math.floor(yesterday.getTime() / 1000));

  const newEditor = createEditor();
  newEditor.typeName('Fresh');
  newEditor.pickers()[0].props.onChange(yesterday);
  newEditor.draw();
  await newEditor.submit();
  newEditor.draw();
  assert.equal(textOf(newEditor.alerts()[0]), 'events.modal.errors.startInPast');
});

test('event DateTimePicker keeps earlier untouched seconds and edited earlier hours while clamping new dates on the floor day', async () => {
  const mountDateTimePicker = (pickerProps) => {
    const runtime = hooks();
    const monthNames = Array.from({ length: 12 }, (_, index) => `M${index + 1}`);
    const weekDays = ['Su', 'Mo', 'Tu', 'We', 'Th', 'Fr', 'Sa'];
    const render = component('src/components/common/DateTimePicker.tsx', 'DateTimePicker', {
      ...runtime,
      useTranslation: () => ({
        t: (key) => {
          if (key === 'common.dateTimePicker.months') return monthNames;
          if (key === 'common.dateTimePicker.weekDays') return weekDays;
          return key;
        }
      }),
      useTimezone: () => ({ use24HourFormat: true }),
      getDaysInMonth,
      getFirstDayOfMonth,
      formatTimestamp: (date) => String(date),
      Modal: 'Modal',
      ModalScrollLayout: ({ children, actions }) => h('div', null, children, actions),
      CalendarNavigation: 'CalendarNavigation',
      EnhancedDropdown: 'EnhancedDropdown',
      SegmentedControl: 'SegmentedControl',
      Button: 'Button',
      Calendar: 'Calendar',
      Clock: 'Clock'
    });
    let tree = runtime.render(render, pickerProps);
    const draw = () => {
      tree = runtime.render(render, pickerProps);
      return tree;
    };
    return {
      draw,
      button: (label) => walk(tree, 'Button').find((node) => textOf(node) === label),
      dropdowns: () => walk(tree, 'EnhancedDropdown')
    };
  };
  const yesterdayStart = new Date();
  yesterdayStart.setDate(yesterdayStart.getDate() - 1);
  yesterdayStart.setHours(15, 0, 30, 0);
  const yesterdayEnd = new Date(yesterdayStart);
  yesterdayEnd.setHours(18, 0, 0, 0);
  const startedEvent = {
    ...savedEvent,
    startTimeUtc: yesterdayStart.toISOString(),
    endTimeUtc: yesterdayEnd.toISOString()
  };
  const updates = [];
  const editor = createEditor({
    event: startedEvent,
    updateEvent: async (_id, request) => {
      updates.push(request);
      return { status: 'saved', saved: startedEvent };
    }
  });
  mountDateTimePicker(editor.pickers()[0].props).button('common.apply').props.onClick();
  mountDateTimePicker(editor.pickers()[1].props).button('common.apply').props.onClick();
  editor.typeName('Kept');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(editor.alerts().length, 0);
  assert.equal(updates.length, 1);
  assert.equal(updates[0].startTime, Math.floor(yesterdayStart.getTime() / 1000));
  assert.equal(updates[0].endTime, Math.floor(yesterdayEnd.getTime() / 1000));

  const endPicker = mountDateTimePicker(editor.pickers()[1].props);
  endPicker.dropdowns()[0].props.onChange('20');
  endPicker.draw();
  endPicker.button('common.apply').props.onClick();
  editor.draw();
  await editor.submit();
  editor.draw();
  const expectedEnd = new Date(yesterdayEnd);
  expectedEnd.setHours(20, 0, 0, 0);
  assert.equal(updates.length, 2);
  assert.equal(updates[1].endTime, Math.floor(expectedEnd.getTime() / 1000));

  const startPicker = mountDateTimePicker(editor.pickers()[0].props);
  startPicker.dropdowns()[0].props.onChange('16');
  startPicker.draw();
  startPicker.button('common.apply').props.onClick();
  editor.draw();
  await editor.submit();
  editor.draw();
  const expectedStart = new Date(yesterdayStart);
  expectedStart.setHours(16, 0, 0, 0);
  assert.equal(updates.length, 2);
  assert.equal(textOf(editor.alerts()[0]), 'events.modal.errors.startInPast');
  assert.equal(editor.startValue().getTime(), expectedStart.getTime());

  const floor = new Date();
  floor.setDate(floor.getDate() + 1);
  floor.setHours(10, 30, 0, 0);
  const early = new Date(floor);
  early.setHours(10, 0, 0, 0);
  let picked = null;
  const floorPicker = mountDateTimePicker({
    opened: true,
    value: early,
    minDate: floor,
    title: 'End',
    onChange: (date) => {
      picked = date;
    },
    onClose: () => undefined
  });
  floorPicker.button('common.apply').props.onClick();
  assert.equal(picked.getTime(), floor.getTime());

  picked = null;
  const nowPicker = mountDateTimePicker({
    opened: true,
    value: early,
    minDate: floor,
    title: 'End',
    onChange: (date) => {
      picked = date;
    },
    onClose: () => undefined
  });
  nowPicker.button('common.dateTimePicker.now').props.onClick();
  nowPicker.draw();
  nowPicker.button('common.apply').props.onClick();
  assert.equal(picked.getTime(), floor.getTime());
});

test('event create timeout unlocks the dialog, shows changeNoAnswer without a title, and avoids duplicate creates when found', async () => {
  const timeout = new DOMException('timed out', 'TimeoutError');
  const start = new Date();
  start.setDate(start.getDate() + 1);
  start.setHours(10, 0, 0, 0);
  const end = new Date(start);
  end.setHours(14, 0, 0, 0);
  const olderSame = {
    id: 1,
    name: 'LAN',
    startTimeUtc: start.toISOString(),
    endTimeUtc: end.toISOString(),
    colorIndex: 1,
    createdAtUtc: '2026-12-01T00:00:00Z'
  };
  let creates = 0;
  const updates = [];
  let listed = [olderSame];
  const editor = createEditor({
    events: [olderSame],
    getEvents: async () => listed,
    createEvent: async () => {
      creates += 1;
      if (creates === 1) throw timeout;
      return { ...olderSame, id: 2 };
    },
    updateEvent: async (id, request) => {
      updates.push({ id, data: request });
      return { status: 'saved', saved: { ...olderSame, id } };
    }
  });
  editor.typeName('LAN');
  editor.pickers()[0].props.onChange(start);
  editor.pickers()[1].props.onChange(end);
  editor.draw();
  await editor.submit();
  editor.draw();

  assert.equal(textOf(editor.alerts()[0]), 'common.errors.changeNoAnswer');
  assert.equal(editor.alerts()[0].props.title, undefined);
  editor.modal().props.onClose();
  assert.equal(editor.closed.length, 1);

  listed = [{ ...olderSame, id: 9 }];
  editor.typeName('LAN edited');
  editor.draw();
  await editor.submit();
  editor.draw();
  assert.equal(creates, 1);
  assert.equal(updates.length, 1);
  assert.equal(updates[0].id, 9);

  let secondCreates = 0;
  const retryEditor = createEditor({
    events: [olderSame],
    getEvents: async () => [olderSame],
    createEvent: async () => {
      secondCreates += 1;
      if (secondCreates === 1) throw timeout;
      return { ...olderSame, id: 10 };
    }
  });
  retryEditor.typeName('LAN');
  retryEditor.pickers()[0].props.onChange(start);
  retryEditor.pickers()[1].props.onChange(end);
  retryEditor.draw();
  await retryEditor.submit();
  retryEditor.draw();
  await retryEditor.submit();
  assert.equal(secondCreates, 2);
});

test('EventContext.createEvent resolves while list reads stay held and adds the event immediately', async () => {
  const created = { ...savedEvent, id: 42 };
  const page = mountEvents(() => ({
    ApiService: {
      getEvents: (...args) => page.held('getEvents')(...args),
      getActiveEvents: (...args) => page.held('getActiveEvents')(...args),
      createEvent: async () => created
    }
  }));
  try {
    await page.settle();
    const returned = await page.drawOnce().createEvent({
      name: created.name,
      startTime: 1894269600,
      endTime: 1894298400,
      colorIndex: created.colorIndex
    });
    assert.deepEqual(returned, created);
    assert.deepEqual(
      page.drawOnce().events.map((item) => item.id),
      [42]
    );
  } finally {
    page.unmount();
  }
});

test('text typed while an event is being saved stays, and the next Save stores it on the same event', async () => {
  const day = new Date();
  day.setDate(day.getDate() + 1);
  day.setHours(10, 0, 0, 0);
  for (const mode of ['edit', 'create']) {
    for (const typing of [true, false]) {
      const label = `${mode}, ${typing ? 'typed during the save' : 'nothing typed'}`;
      const stored = new Map();
      const saves = [];
      const store = (id, request) => {
        const event = {
          id,
          name: request.name,
          description: request.description,
          startTimeUtc: new Date(request.startTime * 1000).toISOString(),
          endTimeUtc: new Date(request.endTime * 1000).toISOString(),
          colorIndex: request.colorIndex,
          createdAtUtc: savedEvent.createdAtUtc,
          updatedAtUtc: `2026-12-02T09:00:0${saves.length}Z`
        };
        stored.set(id, event);
        return event;
      };
      // Each save stores at once and answers when the test says so.
      const answerLater = (value) => {
        const answer = deferred();
        saves.push(() => answer.resolve(value));
        return answer.promise;
      };
      const opened =
        mode === 'edit'
          ? store(7, {
              name: 'Winter LAN',
              startTime: day.getTime() / 1000,
              endTime: day.getTime() / 1000 + 3600,
              colorIndex: 2
            })
          : null;
      const editor = createEditor({
        event: opened,
        initialStart: day,
        createEvent: (request) => answerLater(store(10 + stored.size, request)),
        updateEvent: (id, request) => {
          const current = stored.get(id);
          return answerLater(
            request.expectedUpdatedAtUtc === (current.updatedAtUtc ?? current.createdAtUtc)
              ? { status: 'saved', saved: store(id, request) }
              : { status: 'stale', current }
          );
        }
      });

      editor.typeName('First name');
      editor.draw();
      const first = editor.submit();
      editor.draw();
      if (typing) {
        editor.typeName('Second name');
        editor.draw();
        editor.typeDescription('Hall B');
        editor.draw();
      }
      saves[0]();
      await first;
      editor.draw();
      if (!typing) {
        assert.deepEqual(editor.saved, [true], `${label}: the dialog did not close`);
        continue;
      }

      assert.deepEqual(editor.saved, [], `${label}: the dialog closed over the newer text`);
      assert.equal(editor.nameValue(), 'Second name', label);
      assert.equal(editor.descriptionValue(), 'Hall B', label);
      const save = editor.button('events.modal.actions.saveChanges');
      assert.ok(save, `${label}: the dialog does not edit the stored event`);
      assert.equal(save.props.loading, false, label);

      const second = editor.submit();
      saves[1]();
      await second;
      editor.draw();
      assert.deepEqual(editor.saved, [true], `${label}: the second save did not close the dialog`);
      assert.equal(editor.changedAlerts().length, 0, label);
      assert.deepEqual(
        [...stored.values()].map(({ name, description }) => [name, description]),
        [['Second name', 'Hall B']],
        `${label}: the server does not hold the one event with the newer text`
      );
    }
  }
});
