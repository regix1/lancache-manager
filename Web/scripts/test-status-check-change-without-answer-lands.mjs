import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { ApiError, isAbortError, isUnansweredError } from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { refusal } from './status-check-cancel.mjs';
import { authModule, compileToUrl } from './transpile-module.mjs';

/**
 * Status Check saves the resolver choice and downloads the domain list. When either request gets no
 * answer in time, the page says so, because the change may still go through. That text leaves as soon
 * as the page knows the change went through: from the server's event, before or after the time-out,
 * or from a status read. A refusal keeps its text, and so does a change that did not land.
 *
 * The resolver saves run through the shipped queue: they go out one after another, only the last
 * pick starts a check, and a failed pick puts back the mode the server last named.
 */

const NO_ANSWER = 'common.errors.changeNoAnswer';
const OLD_LIST = '2026-01-01T00:00:00Z';
const NEW_LIST = '2026-01-02T00:00:00Z';
const listOf = (fetchedAtUtc) => ({ fetchedAtUtc });
const timeout = LOST_ANSWERS['the answer took too long'];
const { url: authUrl } = await authModule('admin-session');
const { saveInTurn, unfinishedSave } = await import(
  await compileToUrl('../src/utils/saveQueue.ts', { '@services/auth.service': authUrl })
);

/** The section on its own hub, with the resolver save and the list download held until answered. */
const openSection = async () => {
  const hub = eventHub();
  const server = { mode: 'auto', list: OLD_LIST, readable: true, held: false, checks: [] };
  let page;
  const { draw, unmount } = mount(
    'src/components/features/management/status-check/StatusCheckSection.tsx',
    'StatusCheckSection',
    {
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => hub,
      useMockMode: () => ({ mockMode: false }),
      useSelectionSet: () => ({ selected: new Set() }),
      useClientProbe: () => ({}),
      getCachedStatus: () => null,
      getCachedDomainGroups: () => null,
      RESOLVER_MODE_OPTIONS: [],
      ApiError,
      isAbortError,
      isUnansweredError,
      getErrorMessage: (error) => error.message,
      saveInTurn,
      unfinishedSave,
      getChangeErrorMessage: (error) => (isUnansweredError(error) ? NO_ANSWER : error.message),
      ApiService: {
        getStatusCheck: async () => {
          if (server.held) await page.held('status')();
          if (!server.readable) throw refusal();
          return {
            lastResult: null,
            domainsSource: listOf(server.list),
            isRunning: false,
            operationId: null,
            resolverMode: server.mode
          };
        },
        getCacheDomains: async () => ({ services: [], domainsSource: listOf(server.list) }),
        setStatusCheckResolverMode: (mode) => page.held('save')(mode),
        runStatusCheck: async () => {
          if (server.startHeld) await page.held('start')();
          server.checks.push(server.mode);
          return { operationId: `run-${server.checks.length}` };
        },
        refreshCacheDomains: () => page.held('download')()
      }
    }
  );
  page = heldPage(() => draw({}), unmount);
  await page.settle();
  const card = () => ofType(page.drawOnce(), 'VerdictCard')[0].props;
  const footer = () => ofType(page.drawOnce(), 'TestDomainCard')[0].props.footer.props;
  return {
    server,
    unmount,
    savesOut: () => page.reads.filter((read) => read.api === 'save').map((read) => read.args[0]),
    /** Answers the save that is out; `storedSince` is a mode the server took after it. */
    store: async (storedSince) => {
      const save = page.reads.shift();
      server.mode = storedSince ?? save.args[0];
      save.resolve({ resolverMode: save.args[0] });
      await page.settle();
    },
    push: async (name, event) => {
      hub.deliver(name, event);
      await page.settle();
    },
    answerStatus: async () => {
      server.held = false;
      await page.answer(page.reads.filter((read) => read.api === 'status'));
    },
    mode: () => card().resolverControl.props.value,
    choiceFailure: () => card().runError?.stageKey ?? null,
    listFailure: () => footer().refreshError,
    listUnanswered: () => footer().refreshUnanswered,
    choose: async (mode) => {
      card().resolverControl.props.onChange(mode);
      await page.settle();
    },
    /** Clicks Run Check and holds its start. */
    run: async () => {
      server.startHeld = true;
      card().onRun();
      await page.settle();
      server.startHeld = false;
    },
    refreshList: async () => {
      footer().onRefresh();
      await page.settle();
    },
    fail: async (error) => {
      page.reads.shift().reject(error);
      await page.settle();
    },
    storeMode: (mode) => {
      server.mode = mode;
    },
    storeList: () => {
      server.list = NEW_LIST;
    },
    announceMode: async () => {
      hub.deliver('StatusCheckResolverModeChanged', { resolverMode: server.mode });
      await page.settle();
    },
    announceList: async () => {
      hub.deliver('CacheDomainsRefreshed', {});
      await page.settle();
    },
    reconnect: () => reconnectHub(hub, page)
  };
};

for (const [lost, failure] of Object.entries(LOST_ANSWERS)) {
  test(`a resolver choice that landed leaves no failure text when ${lost}`, async () => {
    const section = await openSection();
    await section.choose('host');
    section.storeMode('host');
    await section.announceMode();
    await section.fail(failure());
    assert.equal(section.mode(), 'host');
    assert.equal(section.choiceFailure(), null);
    section.unmount();
  });
}

for (const [source, learn] of [
  ['event', (section) => section.announceMode()],
  ['read after a reconnect', (section) => section.reconnect()]
]) {
  test(`a resolver choice that lands after its time-out takes the text away on the ${source}`, async () => {
    const section = await openSection();
    await section.choose('host');
    await section.fail(timeout());
    assert.equal(section.mode(), 'auto', 'the mode the server holds is shown');
    assert.equal(section.choiceFailure(), NO_ANSWER, 'the text stays while the save is open');

    section.storeMode('host');
    await learn(section);
    assert.equal(section.mode(), 'host');
    assert.equal(section.choiceFailure(), null);
    section.unmount();
  });
}

test('a resolver choice without an answer keeps its text while another mode is stored', async () => {
  const section = await openSection();
  await section.choose('host');
  await section.fail(timeout());
  section.storeMode('bridge');
  await section.announceMode();
  assert.equal(section.mode(), 'bridge');
  assert.equal(section.choiceFailure(), NO_ANSWER);
  section.unmount();
});

test('a refused resolver choice keeps its text when the same mode is stored later', async () => {
  const section = await openSection();
  await section.choose('host');
  await section.fail(refusal());
  section.storeMode('host');
  await section.announceMode();
  assert.match(section.choiceFailure() ?? '', /resolverMode\.saveFailed$/);
  section.unmount();
});

test('a resolver choice without an answer goes back to the earlier mode when the status cannot be read', async () => {
  const section = await openSection();
  await section.choose('host');
  section.server.readable = false;
  await section.fail(timeout());
  assert.equal(section.choiceFailure(), NO_ANSWER);
  assert.equal(section.mode(), 'auto');

  section.storeMode('host');
  await section.announceMode();
  assert.equal(section.mode(), 'host');
  assert.equal(section.choiceFailure(), null);
  section.unmount();
});

test('a resolver choice without an answer says so before the status read that follows has answered', async () => {
  for (const landed of [false, true]) {
    const section = await openSection();
    await section.choose('host');
    section.server.held = true;
    await section.fail(timeout());
    assert.equal(section.choiceFailure(), NO_ANSWER, 'the text waits for the status read');
    assert.equal(section.mode(), 'host', 'the pick stays while the page asks');

    if (landed) section.storeMode('host');
    await section.answerStatus();
    assert.equal(section.mode(), landed ? 'host' : 'auto');
    assert.equal(section.choiceFailure(), landed ? null : NO_ANSWER);
    section.unmount();
  }
});

test('the event of a late save takes the text away while the status read is still out', async () => {
  const section = await openSection();
  await section.choose('host');
  section.server.held = true;
  await section.fail(timeout());
  section.storeMode('host');
  await section.announceMode();
  assert.equal(section.choiceFailure(), null);
  await section.answerStatus();
  assert.equal(section.mode(), 'host');
  assert.equal(section.choiceFailure(), null);
  section.unmount();
});

const progress = (operationId) => ({ operationId, completedDomains: 0, totalDomains: 10 });
const ended = (operationId) => ({ operationId, success: true, result: null, canceled: false });

for (const [name, meanwhile, shown] of [
  ['nothing else happens', async () => undefined, 'auto'],
  [
    'another person picks a mode',
    async (section) => {
      section.storeMode('bridge');
      await section.announceMode();
    },
    'bridge'
  ],
  [
    'a check starts',
    (section) => section.push('StatusCheckProgress', progress('other-run')),
    'auto'
  ],
  [
    'a check starts and ends',
    async (section) => {
      await section.push('StatusCheckProgress', progress('other-run'));
      await section.push('StatusCheckComplete', ended('other-run'));
    },
    'auto'
  ],
  ['the domain list is reloaded', (section) => section.announceList(), 'auto']
]) {
  test(`a failed save whose status read fails too ends on the mode the server named: ${name}`, async () => {
    const section = await openSection();
    await section.choose('host');
    section.server.readable = false;
    await meanwhile(section);
    await section.fail(refusal());
    assert.equal(section.mode(), shown);
    assert.match(section.choiceFailure() ?? '', /resolverMode\.saveFailed$/);

    section.server.readable = true;
    section.storeMode('host');
    await section.reconnect();
    assert.equal(section.mode(), 'host', 'the stored mode shows once the connection is back');
    section.unmount();
  });
}

test('two quick resolver picks store the second one and run one check with it', async () => {
  const section = await openSection();
  await section.choose('bridge');
  await section.choose('host');
  assert.deepEqual(section.savesOut(), ['bridge'], 'the second save waits for the first');

  await section.store();
  assert.deepEqual(section.savesOut(), ['host']);
  assert.deepEqual(section.server.checks, [], 'the first save starts no check');
  await section.announceMode();
  await section.choose('host');
  assert.deepEqual(section.savesOut(), ['host'], 'the last pick again sends nothing');

  await section.store();
  await section.announceMode();
  assert.equal(section.server.mode, 'host');
  assert.equal(section.mode(), 'host');
  assert.deepEqual(section.server.checks, ['host']);
  assert.equal(section.choiceFailure(), null);
  section.unmount();
});

test('of three quick resolver picks the middle one is never sent', async () => {
  const section = await openSection();
  await section.choose('bridge');
  await section.choose('host');
  await section.choose('auto');
  await section.store();
  assert.deepEqual(section.savesOut(), ['auto']);
  await section.store();
  assert.equal(section.mode(), 'auto');
  assert.deepEqual(section.server.checks, ['auto']);
  assert.deepEqual(section.savesOut(), []);
  section.unmount();
});

for (const [name, failure] of [
  ['refused', refusal],
  ['left without an answer', timeout]
]) {
  test(`a first resolver save that is ${name} while a second waits shows no error`, async () => {
    const section = await openSection();
    await section.choose('bridge');
    await section.choose('host');
    await section.fail(failure());
    assert.equal(section.choiceFailure(), null);
    assert.equal(section.mode(), 'host', 'the newer pick stays on the page');
    assert.deepEqual(section.savesOut(), ['host']);
    await section.store();
    assert.equal(section.mode(), 'host');
    assert.equal(section.choiceFailure(), null);
    assert.deepEqual(section.server.checks, ['host']);
    section.unmount();
  });
}

test('a resolver pick that waits when the page is left is saved and starts no check', async () => {
  const section = await openSection();
  await section.choose('bridge');
  await section.choose('host');
  section.unmount();
  await section.store();
  assert.deepEqual(section.savesOut(), ['host']);
  await section.store();
  assert.equal(section.server.mode, 'host');
  assert.deepEqual(section.server.checks, []);
});

test('a reconnect while a resolver save is out keeps the picked mode on the page', async () => {
  const section = await openSection();
  await section.choose('host');
  await section.reconnect();
  assert.equal(section.mode(), 'host', 'the status read puts the old mode back');
  await section.store();
  assert.equal(section.mode(), 'host');
  assert.equal(section.choiceFailure(), null);
  assert.deepEqual(section.server.checks, ['host']);
  section.unmount();
});

for (const readable of [true, false]) {
  for (const stored of ['auto', 'bridge']) {
    test(`a resolver save that fails after a reconnect goes back to ${stored}, status ${readable ? 'readable' : 'unreadable'}`, async () => {
      const section = await openSection();
      await section.choose('host');
      section.storeMode(stored);
      await section.reconnect();
      assert.equal(section.mode(), 'host', 'the pick stays while its save is out');
      section.server.readable = readable;
      await section.fail(refusal());
      assert.equal(section.mode(), stored);
      assert.match(section.choiceFailure() ?? '', /resolverMode\.saveFailed$/);
      section.unmount();
    });
  }
}

test('a mode saved on another page during a reconnect shows once the own save has ended', async () => {
  const section = await openSection();
  await section.choose('host');
  section.storeMode('bridge');
  await section.reconnect();
  assert.equal(section.mode(), 'host', 'the pick stays while its save is out');
  await section.store('bridge');
  assert.equal(section.mode(), 'bridge');
  assert.equal(section.choiceFailure(), null);
  section.unmount();
});

for (const [name, failure] of [
  ['fails', refusal],
  ['gets no answer', timeout],
  [
    'is refused for another check',
    () => new ApiError({ message: 'busy', status: 409, kind: 'conflict', body: null })
  ]
]) {
  test(`a Run Check that ${name} while a resolver save is out keeps the picked mode`, async () => {
    for (const lands of [true, false]) {
      const section = await openSection();
      await section.run();
      await section.choose('host');
      await section.fail(failure());
      assert.deepEqual(section.savesOut(), ['host']);
      assert.equal(section.mode(), 'host', 'the read after the start puts the old mode back');

      if (lands) await section.store();
      else await section.fail(refusal());
      assert.equal(section.mode(), lands ? 'host' : 'auto');
      assert.deepEqual(section.server.checks, lands ? ['host'] : []);
      section.unmount();
    }
  });
}

test('a list download that landed before its time-out leaves no failure text', async () => {
  const section = await openSection();
  await section.refreshList();
  section.storeList();
  await section.announceList();
  await section.fail(timeout());
  assert.equal(section.listFailure(), null);
  section.unmount();
});

for (const [source, learn] of [
  ['event', (section) => section.announceList()],
  ['read after a reconnect', (section) => section.reconnect()]
]) {
  test(`a list download that lands after its time-out takes the text away on the ${source}`, async () => {
    const section = await openSection();
    await section.refreshList();
    await section.fail(timeout());
    await learn(section);
    assert.equal(section.listFailure(), NO_ANSWER, 'the text stays while the old list is shown');
    assert.equal(section.listUnanswered(), true, 'the footer calls the download failed');

    section.storeList();
    await learn(section);
    assert.equal(section.listFailure(), null);
    section.unmount();
  });
}

test('a refused list download keeps its text when a newer list arrives', async () => {
  const section = await openSection();
  await section.refreshList();
  await section.fail(refusal());
  section.storeList();
  await section.announceList();
  assert.equal(section.listFailure(), 'refused');
  assert.equal(section.listUnanswered(), false);
  section.unmount();
});
