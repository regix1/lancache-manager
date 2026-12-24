import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import {
  CLIENTS,
  EPIC,
  STEAM,
  group,
  mountClients,
  rule,
  sole,
  sorted,
  textOf
} from './clients-page.mjs';
import { bindLifted, findSoleNode, liftHookCallback, parseSource } from './transpile-module.mjs';

/**
 * Management > Clients is one list of clients beside an editor pane. The rule list it edits is
 * replaced whole by every save and the server checks no version, so the page keeps the list as the
 * server last answered it, reloads it when another session saves (`DownloadsRefresh`), and builds
 * each pane's PUT from that list plus only that pane's change. Rule rows are matched by address,
 * traffic and services, never by mode, so a mode another session changed is noticed and reviewed
 * instead of saved beside the edit.
 *
 * The shipped page, its client pane, its Prefill traffic pane, its rule rows and its address picker
 * are drawn here together on a small renderer: each mounted component keeps its own hooks for as
 * long as it stays in the tree under the same key, and a key change remounts it, as React does.
 * Every other component is a stand-in whose props the test reads, the server is a fake that records
 * each request, and the nickname list is a fake context the test changes the way a reload would.
 */

// ---- The event wiring ----

const parseComponent = () => parseSource(CLIENTS, typescript.ScriptKind.TSX);

const eventListDeclaration = () => {
  const sourceFile = parseComponent();
  const declaration = findSoleNode(
    sourceFile,
    'CLIENT_EXCLUSION_EVENTS',
    (node) =>
      typescript.isVariableDeclaration(node) &&
      node.name.getText(sourceFile) === 'CLIENT_EXCLUSION_EVENTS'
  );
  return { sourceFile, declaration };
};

const eventNames = () => {
  const { sourceFile, declaration } = eventListDeclaration();
  return bindLifted(`() => (${declaration.initializer.getText(sourceFile)})`, {})();
};

/**
 * Delivers the event through the component's own subscription effect and its own reload callback,
 * with the debounce fired by hand.
 */
const deliverEvent = ({ saving }) => {
  const loads = [];
  const subscribed = [];
  const unsubscribed = [];
  const scheduled = [];

  const reloadExclusions = bindLifted(
    liftHookCallback(CLIENTS, 'useCallback', 'loadExcludedIps(false)'),
    {
      savingExcludedRef: { current: saving },
      loadExcludedIps: (showLoading) => {
        loads.push(showLoading);
        return Promise.resolve();
      }
    }
  );

  const cleanup = bindLifted(liftHookCallback(CLIENTS, 'useEffect', 'CLIENT_EXCLUSION_EVENTS'), {
    CLIENT_EXCLUSION_EVENTS: eventNames(),
    on: (name, handler) => subscribed.push({ name, handler }),
    off: (name, handler) => unsubscribed.push({ name, handler }),
    scheduleReload: (fn) => scheduled.push(fn),
    reloadExclusions
  })();

  for (const { handler } of subscribed) handler();
  for (const fire of scheduled) fire();

  return { loads, subscribed, unsubscribed, scheduled, cleanup };
};

test('the page answers the event a saved exclusion change raises, and each prefill history event', () => {
  assert.deepEqual(eventNames(), [
    'DownloadsRefresh',
    'PrefillHistoryUpdated',
    'EpicPrefillHistoryUpdated',
    'BattleNetPrefillHistoryUpdated',
    'RiotPrefillHistoryUpdated',
    'XboxPrefillHistoryUpdated'
  ]);
});

test('the event list is checked against the event union, which on and off do not check', () => {
  const { sourceFile, declaration } = eventListDeclaration();
  assert.equal(
    declaration.type?.getText(sourceFile),
    'readonly SignalREventName[]',
    'on and off take a plain string, so this annotation is the only thing catching a stale name'
  );
});

test("another admin's save reaches this page without a reload, through the debounce", () => {
  const { loads, scheduled, subscribed } = deliverEvent({ saving: false });
  assert.equal(
    scheduled.length,
    subscribed.length,
    'each arrival goes through the shared debounce'
  );
  assert.deepEqual(
    loads,
    subscribed.map(() => false),
    'a background reload must not blank the list or disable the controls the user is holding'
  );
});

test('the reload waits only for a save, never for an open draft', () => {
  // The panes keep their own drafts, so a reload while one is open replaces only the saved list;
  // a save's own answer is newer than any read it overlaps, so the reload stands down for it.
  assert.deepEqual(deliverEvent({ saving: true }).loads, []);
});

test('unmounting removes every subscription with the handler it added', () => {
  const { subscribed, unsubscribed, cleanup } = deliverEvent({ saving: false });
  cleanup();
  assert.deepEqual(
    unsubscribed.map((entry) => entry.name),
    subscribed.map((entry) => entry.name)
  );
  for (const [index, entry] of subscribed.entries()) {
    assert.equal(
      unsubscribed[index].handler,
      entry.handler,
      'off has to be given the same handler reference on was given, or the subscription leaks'
    );
  }
});

test('the page asks again once the socket is back', () => {
  const sourceFile = parseComponent();
  const call = findSoleNode(
    sourceFile,
    'reconnect refetch',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(sourceFile) === 'useReconnectRefetch'
  );
  assert.equal(call.arguments[0].getText(sourceFile), 'isConnected');
  assert.equal(
    call.arguments[1].getText(sourceFile),
    'reloadExclusions',
    'a save made while the socket was down raises an event this page never receives'
  );
});

// ---- Loading ----

test('a failed rules read shows the section box with Retry and raises no popup', async () => {
  const page = mountClients({ holdReads: true, groups: [group(1, 'Den', ['10.0.0.1'])] });
  await page.settle();
  page.server.reads.shift().fail('server down');
  await page.settle();
  const box = sole(page.of(page.stubFor('ErrorBlock')), 'error box').props;
  assert.equal(box.title, 'management.sections.clients.errors.failedToLoadExcluded');
  assert.equal(box.message, 'server down');
  assert.deepEqual(page.errors, [], 'a failed load shows the section box, never a popup');
  assert.equal(
    page.of(page.components.ClientPane).length,
    0,
    'a pane on a list that never loaded could save over the whole stored list'
  );
});

test('an older rules read that fails after a newer one succeeded shows no error', async () => {
  const page = mountClients({ holdReads: true, groups: [group(1, 'Den', ['10.0.0.1'])] });
  await page.settle();
  await page.deliver('DownloadsRefresh');
  assert.equal(page.server.reads.length, 2, 'the event started a second read');
  const [older, newer] = page.server.reads.splice(0, 2);
  newer.succeed([rule('10.0.0.1', 'hide')]);
  await page.settle();
  older.fail('server down');
  await page.settle();
  assert.equal(page.of(page.stubFor('ErrorBlock')).length, 0, 'the stale failure drew a box');
  assert.equal(page.modeControl().value, 'hide', 'the newer read is what the pane shows');
});

test('a superseded first read that fails leaves the list loading until the newer read answers', async () => {
  const page = mountClients({ holdReads: true, groups: [group(1, 'Den', ['10.0.0.1'])] });
  await page.settle();
  await page.deliver('DownloadsRefresh');
  const [older, newer] = page.server.reads.splice(0, 2);
  older.fail('server down');
  await page.settle();
  assert.equal(page.of(page.stubFor('ErrorBlock')).length, 0, 'the stale failure drew a box');
  assert.equal(page.of(page.stubFor('ListRowSkeleton')).length, 1, 'the list is still loading');
  assert.equal(page.of(page.components.ClientPane).length, 0, 'a pane drew before the rules');
  newer.succeed([]);
  await page.settle();
  assert.equal(
    page.of(page.stubFor('ListRowSkeleton')).length,
    0,
    'the list never stopped loading'
  );
  assert.equal(page.of(page.components.ClientPane).length, 1);
});

test('a reload begun before a save never replaces the save answer', async () => {
  const page = mountClients({ holdReads: true, groups: [group(1, 'Den', ['10.0.0.1'])] });
  await page.settle();
  page.server.reads.shift().succeed([]);
  await page.settle();
  // The event's read goes out, then the user saves while it is still on its way.
  await page.deliver('DownloadsRefresh');
  const stale = page.server.reads.shift();
  page.server.holdReads = false;
  await page.pickPaneMode('hide');
  await page.save();
  stale.succeed([]);
  await page.settle();
  assert.equal(page.modeControl().value, 'hide', 'the read from before the save rolled it back');
  assert.equal(page.saveBar().dirty, false, 'the saved rule reads as unsaved again');
});

// ---- (1)-(8) ----

test('(1) a typed nickname outlives another session renaming the client, and its Save is checked against the copy it started from', async () => {
  const page = mountClients({
    groups: [group(1, 'Den', ['10.0.0.1'], 's1')],
    knownIps: ['10.0.0.1']
  });
  await page.settle();
  await page.typeNickname('Den PC');
  await page.pickPaneMode('hide');
  // ClientGroupUpdated from another session: the context reloads the list with its rename.
  page.nicknames.groups = [group(1, 'Study', ['10.0.0.1'], 's2')];
  await page.settle();
  assert.equal(page.nicknameInput().value, 'Den PC', 'the reload replaced what the user typed');

  await page.save();
  const update = page.nicknames.writes.find((write) => write.kind === 'update');
  assert.equal(update.body.nickname, 'Den PC');
  assert.equal(
    update.body.expectedUpdatedAtUtc,
    's1',
    'the Save must be checked against the copy the draft started from'
  );
  assert.match(page.failureText(), /pane\.unsavedPart\.nickname/);
  assert.deepEqual(page.server.puts, [], 'the rule is not sent after a stale nickname answer');
});

test("(2) a rule another admin saved while a pane holds a draft is in the pane's next PUT", async () => {
  const page = mountClients({
    groups: [group(1, 'Den', ['10.0.0.1'])],
    knownIps: ['10.0.0.1', '10.0.0.9']
  });
  await page.settle();
  await page.typeNickname('Den PC');
  await page.pickPaneMode('hide');
  page.server.rules = [rule('10.0.0.9', 'exclude')];
  await page.deliver('DownloadsRefresh');
  assert.equal(page.nicknameInput().value, 'Den PC', 'the reload replaced the typed nickname');
  assert.equal(page.modeControl().value, 'hide', 'the reload replaced the picked mode');

  await page.save();
  assert.equal(page.server.puts.length, 1);
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([rule('10.0.0.9', 'exclude'), rule('10.0.0.1', 'hide')]),
    "the PUT dropped the other admin's rule"
  );
});

test('(3) a second pane saved while the first PUT is out waits for it and is built from its answer', async () => {
  const page = mountClients({ groups: [group(1, 'Den', ['10.0.0.1'])], knownIps: ['10.0.0.1'] });
  await page.settle();
  await page.pickPaneMode('hide');
  page.server.holdPuts = true;
  await page.save();
  assert.equal(page.server.puts.length, 1);

  await page.choose('management.sections.clients.list.prefillTraffic');
  await page.pickPaneMode('exclude');
  await page.save();
  assert.equal(page.server.puts.length, 1, 'the second PUT went out before the first answered');

  page.server.holdPuts = false;
  page.server.heldPuts.shift()();
  await page.settle();
  assert.equal(page.server.puts.length, 2);
  assert.deepEqual(
    sorted(page.server.puts[1]),
    sorted([rule('10.0.0.1', 'hide'), rule('', 'exclude', 'prefill', [])]),
    'the second PUT lost the first pane change'
  );
});

test('(4) a save of one client keeps every rule it did not touch, byte for byte', async () => {
  // An all-traffic rule limited to services has no control that edits them, so it is sent as read.
  const kept = [
    rule('10.0.0.5', 'hide'),
    rule('10.0.0.5', 'exclude', 'all', [STEAM, EPIC]),
    rule('', 'exclude', 'prefill', [])
  ];
  const page = mountClients({
    rules: kept,
    groups: [group(1, 'Den', ['10.0.0.1']), group(2, 'Desk', ['10.0.0.5'])],
    knownIps: ['10.0.0.1', '10.0.0.5']
  });
  await page.settle();
  assert.match(page.paneKey(), /group:1/, 'the page opened on the first nickname');
  await page.pickPaneMode('exclude');
  await page.save();
  const body = page.server.puts[0].map((entry) => JSON.stringify(entry));
  for (const entry of kept) {
    assert.ok(
      body.includes(JSON.stringify(entry)),
      `the PUT changed or dropped ${JSON.stringify(entry)}`
    );
  }
  assert.equal(body.length, kept.length + 1);
});

test('(5) addresses the server refuses get no rule and are named in the bar; the rest are saved', async () => {
  const page = mountClients({
    groups: [group(1, 'Den', ['10.0.0.1'])],
    knownIps: ['10.0.0.1', '10.0.0.8', '10.0.0.9']
  });
  await page.settle();
  page.picker().props.chosen.setMany(['10.0.0.8', '10.0.0.9'], true);
  await page.settle();
  await page.pickPaneMode('hide');
  page.nicknames.refuse = ['10.0.0.9'];
  await page.save();

  const members = page.nicknames.writes.find((write) => write.kind === 'members');
  assert.deepEqual(members.ips, ['10.0.0.1', '10.0.0.8', '10.0.0.9']);
  assert.equal(page.server.puts.length, 1, 'a partial nickname save still sends the rule');
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([rule('10.0.0.1', 'hide'), rule('10.0.0.8', 'hide')])
  );
  assert.match(page.failureText(), /errors\.addressesRejected/);
  assert.match(page.failureText(), /10\.0\.0\.9/);
});

test('(6) a new nickname whose rule fails keeps its pane and Retry, and Retry never creates it again', async () => {
  const page = mountClients({ knownIps: ['10.0.0.7'] });
  await page.settle();
  page.footButton().onClick();
  await page.settle();
  assert.match(page.paneKey(), /ClientPane#new:1$/);
  await page.typeNickname('Lab');
  page.picker().props.chosen.setMany(['10.0.0.7'], true);
  await page.settle();
  await page.pickPaneMode('hide');
  page.server.failPuts = 1;
  await page.save();

  const creates = () => page.nicknames.writes.filter((write) => write.kind === 'create');
  assert.equal(creates().length, 1, `no nickname was created: ${page.failureText()}`);
  assert.equal(page.server.puts.length, 1);
  assert.match(page.paneKey(), /ClientPane#new:1$/, 'the pane moved before its rule was saved');
  assert.match(page.failureText(), /pane\.unsavedPart\.rule/);
  assert.equal(page.saveBar().label, 'common.retry');
  assert.equal(page.saveBar().dirty, true, 'Retry is not offered');

  await page.save();
  assert.equal(creates().length, 1, 'Retry created a second nickname');
  assert.equal(page.server.puts.length, 2, 'Retry did not send the rule again');
  assert.deepEqual(page.server.puts[1], [rule('10.0.0.7', 'hide')]);
  assert.match(
    page.paneKey(),
    /ClientPane#group:100$/,
    'the new row was not selected after the save'
  );
});

test("(7) a client's Stats section is its All traffic row alone, and Prefill traffic stays one setting", async () => {
  const page = mountClients({
    rules: [rule('10.0.0.5', 'hide'), rule('', 'exclude', 'prefill'), rule('10.0.0.9', 'exclude')],
    groups: [group(1, 'Desk', ['10.0.0.5']), group(2, 'Pair', ['10.0.0.6', '10.0.0.7'])],
    knownIps: ['10.0.0.5', '10.0.0.6', '10.0.0.7', '10.0.0.9']
  });
  await page.settle();
  assert.deepEqual(
    page.ruleRows().map((entry) => [entry.props.title, entry.props.mode]),
    [['management.sections.clients.trafficAll', 'hide']],
    'the pane draws one All traffic row with its stored mode'
  );
  assert.deepEqual(
    page
      .of(page.stubFor('Button'), page.pane().id)
      .map((entry) => textOf(entry.props.children))
      .filter((label) => /prefill/i.test(label)),
    [],
    'the pane offers no prefill rule of its own'
  );

  page.trafficRow().props.onPickRow('exclude');
  await page.settle();
  await page.save();
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([
      rule('10.0.0.9', 'exclude'),
      rule('', 'exclude', 'prefill'),
      rule('10.0.0.5', 'exclude')
    ])
  );
});

test('(7) a client whose addresses disagree shows Mixed with each address under the row, and a row pick sets them all', async () => {
  const page = mountClients({
    rules: [rule('10.0.0.6', 'hide'), rule('10.0.0.7', 'exclude')],
    groups: [group(2, 'Pair', ['10.0.0.6', '10.0.0.7'])],
    knownIps: ['10.0.0.6', '10.0.0.7']
  });
  await page.settle();
  const addressModes = () =>
    page.trafficRow().props.addresses.map((entry) => [entry.ip, entry.mode]);
  assert.equal(page.modeControl().value, '', 'the control does not read as Mixed');
  assert.match(page.trafficRow().props.line, /pane\.mixedRule/);
  assert.deepEqual(addressModes(), [
    ['10.0.0.6', 'hide'],
    ['10.0.0.7', 'exclude']
  ]);
  assert.equal(page.saveBar().dirty, false, 'an untouched Mixed control reads as a change');

  await page.pickPaneMode('hide');
  assert.deepEqual(
    addressModes(),
    [
      ['10.0.0.6', 'hide'],
      ['10.0.0.7', 'hide']
    ],
    'the addresses did not follow the row pick'
  );
  await page.save();
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([rule('10.0.0.6', 'hide'), rule('10.0.0.7', 'hide')])
  );
});

test('(7) a per-address pick sends only that address, and an untouched Save sends nothing', async () => {
  const page = mountClients({
    rules: [rule('10.0.0.6', 'hide'), rule('10.0.0.7', 'exclude'), rule('', 'exclude', 'prefill')],
    groups: [group(2, 'Pair', ['10.0.0.6', '10.0.0.7', '10.0.0.8'])],
    knownIps: ['10.0.0.6', '10.0.0.7', '10.0.0.8']
  });
  await page.settle();
  await page.save();
  assert.deepEqual(page.server.puts, [], 'a Save with nothing touched sent a PUT');
  assert.equal(page.nicknames.writes.length, 0, 'a Save with nothing touched wrote the nickname');

  const sixth = page.trafficRow().props.addresses.find((entry) => entry.ip === '10.0.0.6');
  sixth.onPick('count');
  await page.settle();
  assert.equal(page.modeControl().value, '', 'the row stopped reading as Mixed');
  await page.save();
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([rule('10.0.0.7', 'exclude'), rule('', 'exclude', 'prefill')]),
    'the pick changed more than its own address'
  );
});

test('(7) a row another session changed asks for a review, and the re-picked mode is the one rule saved', async () => {
  const page = mountClients({
    rules: [rule('10.0.0.5', 'exclude'), rule('10.0.0.9', 'exclude')],
    groups: [group(1, 'Desk', ['10.0.0.5'])],
    knownIps: ['10.0.0.5', '10.0.0.9']
  });
  await page.settle();
  const row = () => page.trafficRow();
  row().props.onPickRow('count');
  await page.settle();

  // Another session changes the same rule; the page reloads it.
  page.server.rules = [rule('10.0.0.5', 'hide'), rule('10.0.0.9', 'exclude')];
  await page.deliver('DownloadsRefresh');
  assert.match(
    row().props.line,
    /pane\.ruleChangedElsewhere \{"mode":"management\.sections\.clients\.modeHide"\}/
  );
  assert.equal(page.saveBar().dirty, false, 'Save is offered before the review');
  assert.match(page.failureText(), /pane\.reviewChangedRules/);
  await page.save();
  assert.deepEqual(page.server.puts, [], 'a Save before the review sent a PUT');

  row().props.onPickRow('hide');
  await page.settle();
  assert.doesNotMatch(row().props.line, /Elsewhere/, 'the re-pick did not answer the review');
  // The pick matches what the other session stored, so nothing is left to save.
  assert.equal(page.saveBar().dirty, false);

  row().props.onPickRow('exclude');
  await page.settle();
  await page.save();
  const deskRules = page.server.puts[0].filter((entry) => entry.ip === '10.0.0.5');
  assert.deepEqual(deskRules, [rule('10.0.0.5', 'exclude')]);
  assert.ok(page.server.puts[0].some((entry) => entry.ip === '10.0.0.9'));
});

test('(7) a row whose rule another session removed says so, and picking Count saves nothing for it', async () => {
  const page = mountClients({
    rules: [rule('10.0.0.5', 'exclude'), rule('10.0.0.9', 'exclude')],
    groups: [group(1, 'Desk', ['10.0.0.5'])],
    knownIps: ['10.0.0.5', '10.0.0.9']
  });
  await page.settle();
  page.trafficRow().props.onPickRow('hide');
  await page.settle();

  page.server.rules = [rule('10.0.0.9', 'exclude')];
  await page.deliver('DownloadsRefresh');
  assert.match(page.trafficRow().props.line, /pane\.ruleRemovedElsewhere/);
  assert.equal(page.saveBar().dirty, false);

  page.trafficRow().props.onPickRow('count');
  await page.settle();
  assert.doesNotMatch(page.trafficRow().props.line, /Elsewhere/, 'Count did not answer the review');
  await page.save();
  assert.ok(
    page.server.puts.every((body) => body.every((entry) => entry.ip !== '10.0.0.5')),
    'a rule another session removed was saved back'
  );
});

/** The Prefill traffic pane's line under its choice. */
const settingLine = (page) =>
  textOf(
    sole(
      page
        .of('div', page.pane().id)
        .filter((entry) => entry.props.className === 'clients-exclusion-row'),
      'prefill setting'
    ).props.children[1]
  );

test('(8) the Prefill traffic choice is matched by its identity, so a mode another session saved is reviewed, not saved beside', async () => {
  const page = mountClients({
    rules: [rule('', 'exclude', 'prefill'), rule('10.0.0.9', 'exclude')],
    knownIps: ['10.0.0.9']
  });
  await page.settle();
  await page.choose('management.sections.clients.list.prefillTraffic');
  assert.equal(page.modeControl().value, 'exclude', 'the stored rule reads as Stats only');
  await page.pickPaneMode('count');

  page.server.rules = [rule('', 'hide', 'prefill'), rule('10.0.0.9', 'exclude')];
  await page.deliver('DownloadsRefresh');
  assert.match(
    settingLine(page),
    /pane\.ruleChangedElsewhere \{"mode":"management\.sections\.clients\.modeHide"\}/
  );
  assert.equal(page.modeControl().value, 'count', 'the reload replaced the Count draft');
  assert.equal(page.saveBar().dirty, false);
  assert.match(page.failureText(), /pane\.reviewChangedRules/);
  await page.save();
  assert.deepEqual(page.server.puts, [], 'a Save before the review sent a PUT');

  await page.pickPaneMode('count');
  await page.save();
  assert.deepEqual(page.server.puts, [[rule('10.0.0.9', 'exclude')]]);
});

test('(8) with no prefill rule stored the choice reads Count, and Stats only or Hidden saves the one any-address rule', async () => {
  const page = mountClients({ rules: [rule('10.0.0.9', 'exclude')], knownIps: ['10.0.0.9'] });
  await page.settle();
  await page.choose('management.sections.clients.list.prefillTraffic');
  assert.equal(page.modeControl().value, 'count');
  assert.equal(page.saveBar().dirty, false, 'an untouched Count reads as a change');

  await page.pickPaneMode('hide');
  await page.save();
  assert.deepEqual(
    sorted(page.server.puts[0]),
    sorted([rule('10.0.0.9', 'exclude'), rule('', 'hide', 'prefill')])
  );
  await page.pickPaneMode('exclude');
  await page.save();
  assert.deepEqual(
    sorted(page.server.puts[1]),
    sorted([rule('10.0.0.9', 'exclude'), rule('', 'exclude', 'prefill')]),
    'a second pick replaced the rule instead of adding one beside it'
  );
});

test('(8) the picker offers only addresses the client can take, and a typed owned address is a row naming its client', async () => {
  const page = mountClients({
    groups: [group(1, 'Gaming PC', ['10.0.0.5'])],
    knownIps: ['10.0.0.5', '10.0.0.6', '10.0.0.7']
  });
  await page.settle();
  page.footButton().onClick();
  await page.settle();
  await page.searchPicker('10.0.0.');
  assert.deepEqual(
    page.pickerOptions().map((entry) => entry.key),
    ['10.0.0.6', '10.0.0.7']
  );
  // The held address is listed after them as a line naming its client, never as a pickable row.
  assert.match(
    page.pickerText(),
    /modals\.clientGroup\.messages\.alreadyNamed {"address":"10\.0\.0\.5","nickname":"Gaming PC"}/
  );
  const addAll = sole(page.of(page.stubFor('Checkbox'), page.picker().id), 'add all box').props;
  assert.equal(addAll.label, 'modals.clientGroup.actions.addAllMatching {"count":2}');
  addAll.onChange();
  await page.settle();
  assert.deepEqual(
    page
      .of(page.stubFor('ClientAddressChip'), page.pane().id)
      .filter((entry) => entry.props.state === 'added')
      .map((entry) => entry.props.ip),
    ['10.0.0.6', '10.0.0.7']
  );

  await page.searchPicker('10.0.0.5');
  assert.deepEqual(page.pickerOptions(), []);
  const lines = page
    .pickerText()
    .split('\n')
    .filter((line) => line.includes('10.0.0.5'));
  assert.deepEqual(lines, [
    '10.0.0.5',
    'modals.clientGroup.messages.alreadyNamed {"address":"10.0.0.5","nickname":"Gaming PC"}'
  ]);
  assert.doesNotMatch(page.pickerText(), /noAddressMatches/);
});

test('(8) when every other address is named the picker says so, not "no matches"', async () => {
  const page = mountClients({
    groups: [
      group(1, 'Gaming PC', ['10.0.0.5']),
      group(2, 'Laptop', ['10.0.0.6']),
      group(3, 'Tablet', ['10.0.0.7'])
    ],
    knownIps: ['10.0.0.5', '10.0.0.6', '10.0.0.7']
  });
  await page.settle();
  page.footButton().onClick();
  await page.settle();
  const empty = sole(page.of(page.stubFor('EmptyState'), page.picker().id), 'empty state').props;
  assert.equal(empty.title, 'modals.clientGroup.emptyStates.everyAddressNamed');
  assert.equal(page.of(page.stubFor('Button'), page.picker().id).length, 0, 'a Clear search shows');
});

test('(8) while nicknames load the card shows its loading state, a new entry waits for them, and a failure shows the box', async () => {
  const page = mountClients({
    groups: [group(1, 'Gaming PC', ['10.0.0.5'])],
    knownIps: ['10.0.0.5', '10.0.0.6', '10.0.0.7']
  });
  page.nicknames.loading = true;
  await page.settle();
  assert.equal(
    page.of(page.stubFor('ListRowSkeleton')).length,
    1,
    'the list shows no loading rows'
  );
  assert.equal(page.of(page.stubFor('PaneSkeleton')).length, 1, 'the pane shows no loading lines');
  assert.equal(page.groupRows(1).length, 0, 'a client row shows before the nicknames');
  // The foot button holds its place while the lists load. Its click picks the new-entry pane,
  // which waits for the nicknames, so its picker never offers an address another client holds.
  page.footButton().onClick();
  await page.settle();
  assert.equal(page.of(page.components.ClientPane).length, 0, 'a pane drew before the nicknames');
  assert.equal(page.of(page.components.AddressPicker).length, 0);

  page.nicknames.loading = false;
  await page.settle();
  assert.equal(page.of(page.stubFor('ListRowSkeleton')).length, 0);
  assert.equal(page.of(page.stubFor('PaneSkeleton')).length, 0);
  await page.searchPicker('10.0.0.');
  assert.deepEqual(
    page.pickerOptions().map((entry) => entry.key),
    ['10.0.0.6', '10.0.0.7']
  );

  // The first read failed, so there is no list yet.
  page.nicknames.loaded = false;
  page.nicknames.error = 'Failed to fetch client groups';
  await page.settle();
  const box = sole(page.of(page.stubFor('ErrorBlock')), 'error box').props;
  assert.equal(box.title, 'management.sections.clients.errors.failedToLoadNicknames');
  assert.equal(box.retryLabel, 'common.retry');
  assert.equal(page.of(page.components.AddressPicker).length, 0);
});
