import assert from 'node:assert/strict';
import test from 'node:test';
import { group, mountClients, rule, rulesChanged } from './clients-page.mjs';
import { ApiError } from './failure-attempt.mjs';

/**
 * Management > Clients: what Retry does after a save that was stored although its answer never
 * came, in the orders where the server refuses that Retry. The pane goes on with its own save, and
 * still names a change that someone else made.
 */

const PREFILL = 'management.sections.clients.list.prefillTraffic';
const HOSTNAMES = 'management.sections.clients.list.hostnameLookup';
// The whole box: a title in it would call the save failed.
const NO_ANSWER = /^The save got no answer$/;
const REFUSED = /common\.changedElsewhere/;

const noAnswer = () => Object.assign(new Error('The save got no answer'), { name: 'TimeoutError' });

const openPage = async (options) => {
  const page = mountClients({
    groups: [group(1, 'Den', ['10.0.0.1'])],
    knownIps: ['10.0.0.1', '10.0.0.2'],
    ...options
  });
  await page.settle();
  return page;
};

const pickAddress = async (page, address) => {
  page
    .pickerOptions()
    .find((entry) => String(entry.key).includes(address))
    .props.onClick({ detail: 1 });
  await page.settle();
};

/** Opens "Add nickname", types `Lab` and picks 10.0.0.2. */
const fillNewNickname = async (page) => {
  page.footButton().onClick();
  await page.settle();
  await page.typeNickname('Lab');
  await pickAddress(page, '10.0.0.2');
};

/** The next `name` write is stored, and its answer is lost. */
const loseAnswer = async (page, name) => {
  const write = page.groupWrites[name];
  page.groupWrites[name] = async (...args) => {
    page.groupWrites[name] = write;
    await write(...args);
    throw noAnswer();
  };
  await page.settle();
};

const labs = (page) => page.nicknames.groups.filter((entry) => entry.nickname === 'Lab');

test('a create refused for the nickname its own late first create stored goes on as an edit', async () => {
  const page = await openPage();
  await fillNewNickname(page);
  const create = page.groupWrites.createClientGroup;
  let sent = 0;
  page.groupWrites.createClientGroup = async (body) => {
    sent += 1;
    if (sent === 1) throw noAnswer();
    // The first create is stored while the second one waits behind it.
    await create(body);
    throw new ApiError({ status: 400, kind: 'http', body: { error: 'taken' }, message: 'taken' });
  };
  await page.settle();
  await page.save();
  assert.match(page.failureText(), NO_ANSWER);

  await page.save();
  assert.equal(page.failureText(), '');
  assert.equal(labs(page).length, 1);
  assert.match(page.paneKey(), /group:100/, 'the new nickname opens');
});

test('an address someone else gave the new nickname before Retry is kept', async () => {
  const page = await openPage();
  await fillNewNickname(page);
  await loseAnswer(page, 'createClientGroup');
  await page.save();
  assert.match(page.failureText(), NO_ANSWER);
  labs(page)[0].memberIps.push('10.0.0.9');
  await page.settle();

  await page.save();
  assert.equal(page.failureText(), '');
  assert.deepEqual(
    labs(page).map((entry) => entry.memberIps),
    [['10.0.0.2', '10.0.0.9']]
  );
});

test('an edit whose field write and then whose address write lost its answer ends saved, and so does the next edit', async () => {
  const page = await openPage();
  await page.typeNickname('Den PC');
  await pickAddress(page, '10.0.0.2');
  await loseAnswer(page, 'updateClientGroup');
  await page.save();
  assert.match(page.failureText(), NO_ANSWER, 'the field write');
  await loseAnswer(page, 'setMembers');
  await page.save();
  assert.match(page.failureText(), NO_ANSWER, 'the address write');

  await page.save();
  assert.equal(page.failureText(), '');
  await page.typeNickname('Den 3');
  await page.save();
  assert.equal(page.failureText(), '');
  assert.equal(page.nicknames.groups[0].nickname, 'Den 3');
  assert.deepEqual(page.nicknames.groups[0].memberIps, ['10.0.0.1', '10.0.0.2']);
});

test("someone else's change after a lost answer is still named, and nothing is written over it", async () => {
  const page = await openPage();
  await page.typeNickname('Den PC');
  await loseAnswer(page, 'updateClientGroup');
  await page.save();
  const theirs = {
    ...group(1, 'Den PC', ['10.0.0.1', '10.0.0.9'], 'theirs'),
    description: 'Upstairs'
  };
  page.nicknames.groups = [theirs];
  await page.settle();

  await page.save();
  assert.match(page.failureText(), REFUSED);
  assert.deepEqual(page.nicknames.groups, [theirs]);
});

test('a value another person stored after a save of it was refused here is kept and named', async () => {
  const page = await openPage();
  const storeTheirs = async (nickname, stamp) => {
    page.nicknames.groups = [group(1, nickname, ['10.0.0.1'], stamp)];
    await page.settle();
  };
  await storeTheirs('Attic', 'their first');
  await page.typeNickname('Lab');
  await page.save();
  assert.match(page.failureText(), REFUSED);
  await storeTheirs('Lab', 'their second');
  await page.typeNickname('Den PC');
  await page.save();
  assert.match(page.failureText(), REFUSED);
  assert.equal(page.nicknames.groups[0].nickname, 'Lab');

  for (const title of ['Den', PREFILL]) {
    // The page's own reads fail, so it keeps the version it started from.
    const rules = [rule('10.0.0.8', 'hide')];
    const rulePage = await openPage({ rules });
    await rulePage.choose(title);
    let stored = { rules: [...rules, rule('10.0.0.9', 'exclude')], version: 'their first' };
    let refused = [];
    rulePage.api.getStatsExclusions = async (signal) => {
      if (signal === undefined) throw new Error('The connection is down');
      return { ...stored, unmeasuredPrefillPlatforms: [] };
    };
    rulePage.api.updateStatsExclusionRules = async (sent, version) => {
      if (version !== stored.version) {
        refused = sent;
        throw rulesChanged();
      }
      stored = { rules: sent, version: 'ours' };
      return stored;
    };
    await rulePage.pickPaneMode('hide');
    await rulePage.save();
    assert.match(rulePage.failureText(), /The rules were changed/, title);
    stored = { rules: refused, version: 'their second' };
    await rulePage.pickPaneMode('exclude');
    await rulePage.save();
    assert.match(rulePage.failureText(), /The rules were changed/, title);
    assert.equal(stored.version, 'their second', title);
  }
});

test('a nickname turned down here and then stored by another person is kept, and a save without an answer still goes on', async () => {
  for (const answered of [true, false]) {
    const page = await openPage();
    if (!answered) {
      await page.typeNickname('Den PC');
      await loseAnswer(page, 'updateClientGroup');
      await page.save();
      assert.match(page.failureText(), NO_ANSWER);
    }
    const write = page.groupWrites.updateClientGroup;
    page.groupWrites.updateClientGroup = async () => {
      page.groupWrites.updateClientGroup = write;
      throw new ApiError({ status: 400, kind: 'http', body: { error: 'taken' }, message: 'taken' });
    };
    await page.settle();
    await page.typeNickname('Lab');
    await page.save();
    assert.match(page.failureText(), /taken/);

    if (answered) {
      page.nicknames.groups = [group(1, 'Lab', ['10.0.0.1'], 'theirs')];
      await page.settle();
    }
    await page.typeNickname('Attic');
    await page.save();
    if (answered) assert.match(page.failureText(), REFUSED);
    else assert.equal(page.failureText(), '');
    assert.equal(page.nicknames.groups[0].nickname, answered ? 'Lab' : 'Attic');
  }
});

test('a rule Retry sent before the list was read again passes its own stored save, and no other', async () => {
  for (const title of ['Den', PREFILL]) {
    for (const theirs of [false, true]) {
      // A page without one stored rule shows the failed read in place of its panes.
      const page = await openPage({ rules: [rule('10.0.0.8', 'hide')] });
      await page.choose(title);
      await page.pickPaneMode('hide');
      const versions = [];
      let stored = { rules: [], version: 'v1' };
      page.api.getStatsExclusions = async () => {
        throw new Error('The connection is down');
      };
      page.api.updateStatsExclusionRules = async (rules, version) => {
        versions.push(version);
        if (versions.length === 1) {
          stored = {
            rules: theirs ? [...rules, rule('10.0.0.9', 'exclude')] : rules,
            version: 'v2'
          };
          throw noAnswer();
        }
        if (version !== stored.version) throw rulesChanged();
        stored = { rules, version: 'v3' };
        return stored;
      };
      await page.save();
      assert.match(page.failureText(), NO_ANSWER);

      page.api.getStatsExclusions = async () => ({ ...stored, unmeasuredPrefillPlatforms: [] });
      await page.save();
      const label = `${title}, ${theirs ? 'their' : 'own'} change`;
      if (theirs) {
        assert.match(page.failureText(), /The rules were changed/, label);
        assert.equal(stored.version, 'v2', label);
      } else {
        assert.equal(page.failureText(), '', label);
        assert.equal(versions.at(-1), 'v2', label);
        assert.equal(page.modeControl().value, 'hide', label);
      }
    }
  }
});

test('a rule stored without an answer is no draft after Retry, so a later change shows as stored', async () => {
  for (const title of ['Den', PREFILL]) {
    const page = await openPage();
    await page.choose(title);
    await page.pickPaneMode('hide');
    page.server.holdPuts = true;
    await page.save();
    page.server.holdPuts = false;
    page.server.rules = page.server.puts[0];
    page.server.heldPutRejects.shift()(noAnswer());
    await page.settle();
    assert.match(page.failureText(), NO_ANSWER, title);

    await page.save();
    assert.equal(page.failureText(), '', title);
    page.server.rules = page.server.rules.map((entry) => ({ ...entry, mode: 'exclude' }));
    await page.deliver('DownloadsRefresh');
    assert.equal(page.modeControl().value, 'exclude', title);
    assert.equal(page.failureText(), '', title);
  }
});

test('a rule whose save got no answer after its nickname was stored is not called unsaved', async () => {
  const page = await openPage();
  await page.typeNickname('Den PC');
  await page.pickPaneMode('hide');
  page.server.holdPuts = true;
  await page.save();
  page.server.heldPutRejects.shift()(noAnswer());
  await page.settle();
  assert.equal(page.nicknames.groups[0].nickname, 'Den PC');
  assert.match(page.failureText(), NO_ANSWER);
});

test('a hostname lookup save without an answer is not called failed, and a refused one is', async () => {
  for (const [write, title] of [
    ['setSettings', 'saveFailed'],
    ['setEnabled', 'switchNotSaved']
  ])
    for (const failure of [noAnswer(), new Error('Refused')]) {
      const page = await openPage();
      await page.choose(HOSTNAMES);
      page.of(page.stubFor('ToggleSwitch'), page.pane().id)[0].props.onChange('on');
      page.hostnames[write] = () => Promise.reject(failure);
      await page.settle();
      await page.save();
      assert.equal(
        page.failureText(),
        failure.message === 'Refused'
          ? `management.sections.clients.hostnames.${title} Refused`
          : failure.message,
        write
      );
    }
});

test('a row left and opened again while its first save runs keeps what was typed since', async () => {
  const page = await openPage();
  await page.choose('10.0.0.2');
  await page.typeNickname('Lab');
  const create = page.groupWrites.createClientGroup;
  const gate = Promise.withResolvers();
  page.groupWrites.createClientGroup = async (body) => {
    await gate.promise;
    return create(body);
  };
  await page.settle();
  await page.save();
  await page.choose('Den');
  await page.choose('10.0.0.2');
  await page.typeNickname('typed since');
  gate.resolve();
  await page.settle();
  assert.equal(page.nicknameInput().value, 'typed since');
});
