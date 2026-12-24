import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { ApiError, isAbortError, isTimeoutError } from './failure-attempt.mjs';

/**
 * Status Check saves the resolver choice and downloads the domain list. When either request gets no
 * answer in time, the page says so, because the change may still go through. That text leaves as soon
 * as the page knows the change went through: from the server's event, before or after the time-out,
 * or from a status read. A refusal keeps its text, and so does a change that did not land.
 */

const NO_ANSWER = 'common.errors.changeNoAnswer';
const OLD_LIST = '2026-01-01T00:00:00Z';
const NEW_LIST = '2026-01-02T00:00:00Z';
const listOf = (fetchedAtUtc) => ({ fetchedAtUtc });
const timeout = () => new DOMException('signal timed out', 'TimeoutError');
const refusal = () => new ApiError({ message: 'refused', status: 500, kind: 'http', body: null });

/** The section on its own hub, with the resolver save and the list download held until answered. */
const openSection = async () => {
  const hub = eventHub();
  const server = { mode: 'auto', list: OLD_LIST, readable: true };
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
      isTimeoutError,
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => (isTimeoutError(error) ? NO_ANSWER : error.message),
      ApiService: {
        getStatusCheck: async () => {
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
    mode: () => card().resolverControl.props.value,
    choiceFailure: () => card().runError?.stageKey ?? null,
    listFailure: () => footer().refreshError,
    choose: async (mode) => {
      card().resolverControl.props.onChange(mode);
      await page.settle();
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

test('a resolver choice that landed before its time-out leaves no failure text', async () => {
  const section = await openSection();
  await section.choose('host');
  section.storeMode('host');
  await section.announceMode();
  await section.fail(timeout());
  assert.equal(section.mode(), 'host');
  assert.equal(section.choiceFailure(), null);
  section.unmount();
});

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
  section.unmount();
});
