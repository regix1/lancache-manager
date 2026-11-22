import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { failedAttempt, failedWith } from './failure-attempt.mjs';
import { compileTree, inert, make } from './transpile-module.mjs';

/**
 * Management > Clients drawn whole for an admin on a small renderer: the shipped page, its client
 * pane, its Prefill traffic pane, its rule rows and its address picker. Each mounted component
 * keeps its own hooks for as long as it stays in the tree under the same key, and a key change
 * remounts it, as React does. Every other component is a stand-in whose props a test reads, the
 * server is a fake that records each request, and the nickname list is a fake context a test
 * changes the way a reload would.
 */

const SECTIONS = 'src/components/features/management/sections';
export const CLIENTS = `${SECTIONS}/ClientsSection.tsx`;
const CLIENT_PANE = `${SECTIONS}/ClientPane.tsx`;
const PREFILL_PANE = `${SECTIONS}/PrefillTrafficPane.tsx`;
const RULE_ROW = `${SECTIONS}/RuleRow.tsx`;
const ADDRESS_PICKER = `${SECTIONS}/AddressPicker.tsx`;
const SELECTION_SET = 'src/hooks/useSelectionSet.ts';

const clientsSave = await import(await compileTree(`../${SECTIONS}/clientsSave.ts`));
const ipAddress = await import(await compileTree('../src/utils/ipAddress.ts'));
const clientLabel = await import(await compileTree('../src/utils/clientLabel.ts'));
const prefillConstants = await import(
  await compileTree('../src/components/features/prefill/persistentPrefillConstants.ts')
);
export const [STEAM, EPIC] = prefillConstants.PERSISTENT_PREFILL_SERVICES.map(
  (item) => item.service
);

/** Where the prefill runs of each network mode are recorded. */
export const MODES = [
  { mode: 'host', runAddress: '172.16.2.104' },
  { mode: 'bridge', runAddress: '172.22.0.1' }
];

/** The nickname the Clients rule tests name, its id, and an address of it no prefill run uses. */
export const DESK = 'Desk';
export const DESK_ID = 1;
export const DESK_ADDRESS = '192.168.1.30';
/** The list filter that shows the clients a rule leaves out of the stats. */
export const NOT_COUNTED = 'notCounted';

// ---- The renderer ----

const t = (key, params) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`);
const translation = { t, i18n: { language: 'en', exists: () => true } };
const clone = (value) => JSON.parse(JSON.stringify(value));

// The hooks every component is compiled with hand off to the instance being drawn.
let drawing = null;
const hooks = Object.fromEntries(
  ['useState', 'useRef', 'useMemo', 'useCallback', 'useEffect', 'useLayoutEffect', 'useId'].map(
    (name) => [name, (...args) => drawing.hooks[name](...args)]
  )
);

const stubs = new Map();
/** Draws nothing; the test reads the props it was given. One function per name, shared. */
const stub = (name) => {
  if (!stubs.has(name)) {
    const component = () => null;
    Object.defineProperty(component, 'name', { value: name });
    stubs.set(name, component);
  }
  return stubs.get(name);
};

/** What `path` reads for each name it imports: the real value where one is given, else a stand-in. */
const bindingsFor = (path, real) =>
  withStubs(path, {}, (local) =>
    local in real ? real[local] : /^[A-Z]/.test(local) ? stub(local) : inert()
  );

const sharedReal = {
  React: { ...React, ...hooks },
  ...hooks,
  ...clientsSave,
  ...ipAddress,
  ...clientLabel,
  ...prefillConstants,
  useTranslation: () => translation,
  noAutofill: {},
  getErrorMessage: (error) => error.message,
  failedAttempt,
  failedWith
};
const useSelectionSet = make(
  SELECTION_SET,
  'useSelectionSet',
  bindingsFor(SELECTION_SET, sharedReal)
);

export const textOf = (node) => {
  if (Array.isArray(node)) return node.map(textOf).join('');
  if (typeof node === 'string' || typeof node === 'number') return String(node);
  if (React.isValidElement(node)) return textOf(node.props.children);
  return '';
};

/** The text an element holds itself, without the text of the elements inside it. */
const ownText = (node) => {
  if (Array.isArray(node)) return node.map(ownText).join('');
  if (typeof node === 'string' || typeof node === 'number') return String(node);
  return '';
};

export const rule = (ip, mode, traffic = 'all', services = []) => ({ ip, mode, traffic, services });
export const group = (id, nickname, memberIps, updatedAtUtc = `s${id}`) => ({
  id,
  nickname,
  description: null,
  separateMemberRows: false,
  memberIps,
  updatedAtUtc
});
/** Each rule as one line, its fields in one order, the list in one order. */
export const sorted = (rules) =>
  rules
    .map((entry) => JSON.stringify(rule(entry.ip, entry.mode, entry.traffic, entry.services)))
    .sort((a, b) => a.localeCompare(b));
export const sole = (entries, label) => {
  assert.equal(entries.length, 1, `expected one ${label}, found ${entries.length}`);
  return entries[0];
};

/**
 * The Clients page mounted whole for an admin, over a fake server holding `rules` and a nickname
 * list holding `groups`. Every rules read also answers `prefillRunAddresses`, the addresses prefill
 * runs were recorded under.
 */
export const mountClients = ({
  rules = [],
  groups = [],
  knownIps = [],
  holdReads = false,
  prefillRunAddresses = []
} = {}) => {
  const server = {
    rules: clone(rules),
    puts: [],
    heldPuts: [],
    holdPuts: false,
    failPuts: 0,
    reads: [],
    holdReads
  };
  const nicknames = {
    groups: clone(groups),
    loading: false,
    error: null,
    writes: [],
    refuse: [],
    nextId: 100,
    stamp: 50
  };
  const errors = [];
  const handlers = new Map();

  const ApiService = new Proxy(
    {
      getStatsExclusions: () =>
        server.holdReads
          ? new Promise((resolve, reject) =>
              server.reads.push({
                succeed: (answer) =>
                  resolve({
                    rules: clone(answer),
                    unmeasuredPrefillPlatforms: [],
                    prefillRunAddresses: clone(prefillRunAddresses)
                  }),
                fail: (message) => reject(new Error(message))
              })
            )
          : Promise.resolve({
              rules: clone(server.rules),
              unmeasuredPrefillPlatforms: [],
              prefillRunAddresses: clone(prefillRunAddresses)
            }),
      updateStatsExclusionRules: (body) => {
        server.puts.push(clone(body));
        const store = () => {
          server.rules = clone(body);
          return { rules: clone(body) };
        };
        if (server.failPuts > 0) {
          server.failPuts -= 1;
          return Promise.reject(new Error('The rule save failed'));
        }
        if (server.holdPuts)
          return new Promise((resolve) => server.heldPuts.push(() => resolve(store())));
        return Promise.resolve(store());
      }
    },
    { get: (target, key) => (key in target ? target[key] : () => new Promise(() => undefined)) }
  );

  const nextStamp = () => `s${(nicknames.stamp += 1)}`;
  const findGroup = (id) => nicknames.groups.find((entry) => entry.id === id) ?? null;
  const replaceGroup = (next) => {
    nicknames.groups = nicknames.groups.map((entry) => (entry.id === next.id ? next : entry));
  };
  // The context's writes reload the list before they answer, so the fake list moves with them.
  const groupWrites = {
    createClientGroup: async (body) => {
      nicknames.writes.push({ kind: 'create', body: clone(body) });
      const rejectedIps = body.initialIps.filter((ip) => nicknames.refuse.includes(ip));
      const made = {
        ...group(nicknames.nextId++, body.nickname, []),
        description: body.description ?? null,
        separateMemberRows: body.separateMemberRows,
        memberIps: body.initialIps.filter((ip) => !rejectedIps.includes(ip)),
        updatedAtUtc: nextStamp()
      };
      nicknames.groups = [...nicknames.groups, made];
      return { status: 'created', ...clone(made), rejectedIps };
    },
    updateClientGroup: async (id, body) => {
      nicknames.writes.push({ kind: 'update', id, body: clone(body) });
      const current = findGroup(id);
      if (body.expectedUpdatedAtUtc !== current.updatedAtUtc)
        return { status: 'stale', error: 'stale', currentGroup: clone(current) };
      const next = {
        ...current,
        nickname: body.nickname,
        description: body.description ?? null,
        separateMemberRows: body.separateMemberRows,
        updatedAtUtc: nextStamp()
      };
      replaceGroup(next);
      return { status: 'saved', ...clone(next) };
    },
    setMembers: async (id, ips, expected) => {
      nicknames.writes.push({ kind: 'members', id, ips: [...ips], expected });
      const current = findGroup(id);
      if (expected !== current.updatedAtUtc)
        return { status: 'stale', error: 'stale', currentGroup: clone(current) };
      const rejectedIps = ips.filter((ip) => nicknames.refuse.includes(ip));
      const next = {
        ...current,
        memberIps: ips.filter((ip) => !rejectedIps.includes(ip)),
        updatedAtUtc: nextStamp()
      };
      replaceGroup(next);
      return { status: 'saved', group: clone(next), rejectedIps };
    }
  };
  const useClientGroups = () => ({
    clientGroups: nicknames.groups,
    loading: nicknames.loading,
    error: nicknames.error,
    refreshGroups: async () => undefined,
    deleteClientGroup: async () => undefined,
    getGroupById: findGroup,
    getGroupForIp: (ip) => nicknames.groups.find((entry) => entry.memberIps.includes(ip)) ?? null,
    ...groupWrites
  });
  const hostnames = { enabled: false, getHostnameForIp: () => null };
  const signalR = {
    on: (name, handler) => handlers.set(name, [...(handlers.get(name) ?? []), handler]),
    off: (name, handler) =>
      handlers.set(
        name,
        (handlers.get(name) ?? []).filter((registered) => registered !== handler)
      ),
    isConnected: true
  };
  // The debounces fire at once; the order of answers is what these cases hold still.
  const runNow = (fn) => fn();
  const stats = { refreshStats: async () => undefined };
  const downloads = { refreshDownloads: async () => undefined };
  const known = { clientIps: knownIps, loading: false };

  const real = {
    ...sharedReal,
    useSelectionSet,
    useClientGroups,
    useClientHostnames: () => hostnames,
    useTimeoutCallback: () => runNow,
    ApiService
  };
  const live = new Set();
  const component = (path, name, extra = {}) => {
    const made = make(path, name, bindingsFor(path, { ...real, ...extra }));
    live.add(made);
    return made;
  };
  const RuleRow = component(RULE_ROW, 'RuleRow');
  const AddressPicker = component(ADDRESS_PICKER, 'AddressPicker');
  const ClientPane = component(CLIENT_PANE, 'ClientPane', { RuleRow, AddressPicker });
  const PrefillTrafficPane = component(PREFILL_PANE, 'PrefillTrafficPane', { RuleRow });
  const ClientsSection = component(CLIENTS, 'ClientsSection', {
    ClientPane,
    PrefillTrafficPane,
    useIsDesktop: () => true,
    useHeldValue: (value) => value,
    useReconnectRefetch: () => undefined,
    useSignalR: () => signalR,
    useStats: () => stats,
    useDownloads: () => downloads,
    useKnownClientIps: () => known
  });

  const stores = new Map();
  let drawn = [];
  const visit = (node, path, owner, out, seen) => {
    if (Array.isArray(node)) {
      node.forEach((child, index) => visit(child, `${path}.${index}`, owner, out, seen));
      return;
    }
    if (!React.isValidElement(node)) return;
    const { type, props } = node;
    if (type === React.Fragment) {
      visit(props.children, `${path}/Fragment`, owner, out, seen);
      return;
    }
    const name = typeof type === 'string' ? type : type.name;
    const id = `${path}/${name}${node.key === null ? '' : `#${node.key}`}`;
    out.push({ type, props, key: node.key, owner, id });
    if (live.has(type)) {
      seen.add(id);
      if (!stores.has(id)) stores.set(id, hookStore());
      const outer = drawing;
      drawing = stores.get(id);
      let output;
      try {
        output = drawing.draw(() => type(props));
      } finally {
        drawing = outer;
      }
      visit(output, id, id, out, seen);
      return;
    }
    for (const [prop, value] of Object.entries(props)) {
      // A menu's items are a function of its close callback.
      if (prop === 'children' && typeof value === 'function')
        visit(
          value(() => undefined),
          `${id}.${prop}`,
          owner,
          out,
          seen
        );
      else visit(value, `${id}.${prop}`, owner, out, seen);
    }
  };
  const pageProps = {
    isAdmin: true,
    authMode: 'authenticated',
    mockMode: false,
    onError: (message) => errors.push(message),
    onSuccess: () => undefined
  };
  const render = () => {
    const out = [];
    const seen = new Set();
    visit(React.createElement(ClientsSection, pageProps), 'page', null, out, seen);
    for (const [id, store] of stores) {
      if (seen.has(id)) continue;
      store.unmount();
      stores.delete(id);
    }
    drawn = out;
    return out;
  };

  const settle = async () => {
    for (let pass = 0; pass < 10; pass += 1) {
      await turn();
      render();
    }
  };
  const of = (type, owner) =>
    drawn.filter((entry) => entry.type === type && (owner === undefined || entry.owner === owner));

  /** The client pane or the Prefill traffic pane on screen. */
  const pane = () => sole([...of(ClientPane), ...of(PrefillTrafficPane)], 'pane');
  const saveBar = () => sole(of(stub('SaveBar'), pane().id), 'save bar').props;
  const describe = (element) =>
    element === null || element === undefined
      ? ''
      : `${element.props.title ?? ''} ${textOf(element.props.children)}`.trim();
  const ruleRows = () => of(RuleRow, pane().id);
  const trafficRow = (traffic) =>
    sole(
      ruleRows().filter((entry) => entry.props.kind.traffic === traffic),
      `${traffic} traffic row`
    );
  // A row draws its own control first, then one per address under "Per-address settings".
  const modeControl = () =>
    of(stub('SegmentedControl'), trafficRow('all').id).find((entry) =>
      entry.props.options.some((option) => option.value === 'hide')
    ).props;
  const nicknameInput = () =>
    sole(
      of(stub('TextInput'), pane().id).filter(
        (entry) => entry.props['aria-label'] === 'management.sections.clients.fields.nickname'
      ),
      'nickname field'
    ).props;
  const picker = () => sole(of(AddressPicker), 'address picker');
  // A settings row, by the localization key of its title (`t` above hands keys back unchanged).
  const listRow = (title) =>
    sole(
      of(stub('ListRow')).filter((entry) => entry.props.title === title),
      `list row ${title}`
    ).props;
  // The rows drawn for nickname `id`, found by the row key the page gives a nickname's row.
  const groupRows = (id) => of(stub('ListRow')).filter((entry) => entry.key === `group:${id}`);
  // The list's filter control, found by its Not counted option.
  const notCountedFilter = () => {
    const filters = of(stub('SegmentedControl')).find((entry) =>
      entry.props.options.some((option) => option.value === NOT_COUNTED)
    );
    assert.ok(filters, 'the list draws its filter control');
    return filters;
  };
  const footButton = () =>
    sole(
      of(stub('Button')).filter((entry) =>
        /management\.sections\.clients\.(addNickname|nameSelected)/.test(
          textOf(entry.props.children)
        )
      ),
      'foot button'
    ).props;

  return {
    server,
    nicknames,
    errors,
    render,
    settle,
    of,
    stubFor: stub,
    pane,
    paneKey: () => pane().id,
    saveBar,
    failureText: () => describe(saveBar().failure),
    save: async () => {
      saveBar().onSave();
      await settle();
    },
    modeControl,
    pickPaneMode: async (mode) => {
      modeControl().onChange(mode);
      await settle();
    },
    nicknameInput,
    typeNickname: async (value) => {
      nicknameInput().onChange({ target: { value } });
      await settle();
    },
    ruleRows,
    trafficRow,
    picker,
    pickerOptions: () => of('button', picker().id).filter((entry) => entry.props.role === 'option'),
    // Each drawn element's own text, so a line is not counted again through its parents.
    pickerText: () =>
      drawn
        .filter((entry) => entry.owner === picker().id && typeof entry.type === 'string')
        .map((entry) => ownText(entry.props.children))
        .filter((line) => line !== '')
        .join('\n'),
    searchPicker: async (value) => {
      sole(of(stub('SearchInput'), picker().id), 'picker search').props.onChange({
        target: { value }
      });
      await settle();
    },
    groupRows,
    groupRow: (id) => sole(groupRows(id), `list row of nickname ${id}`).props,
    notCountedFilter,
    footButton,
    choose: async (title) => {
      listRow(title).onSelect();
      await settle();
    },
    deliver: async (name) => {
      for (const handler of handlers.get(name) ?? []) handler({});
      await settle();
    },
    components: { ClientPane, PrefillTrafficPane, RuleRow, AddressPicker }
  };
};
