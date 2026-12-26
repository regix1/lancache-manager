import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import {
  bindLifted,
  collectNodes,
  findSoleNode,
  liftHookCallback,
  parseSource
} from './transpile-module.mjs';

/**
 * The retro table owns the fetch while it is showing, so the row count the page reads comes back
 * from the table. Getting that handover wrong once emptied the page: the table reported the zero it
 * holds before its first response, the page replaced the whole view with its empty-range notice,
 * and unmounting the table aborted the very fetch that would have corrected the number.
 *
 * Every assertion below drives the arrow that ships, lifted out of the component or the hook, so a
 * guard that stops holding fails here rather than on someone's screen.
 */

const RETRO_HOOK = 'src/components/features/downloads/useRetroDownloads.ts';
const RETRO_VIEW = 'src/components/features/downloads/RetroView.tsx';
const DOWNLOADS_TAB = 'src/components/features/downloads/DownloadsTab.tsx';

const downloadsTab = parseSource(DOWNLOADS_TAB, ts.ScriptKind.TSX);

const retroView = parseSource(RETRO_VIEW, ts.ScriptKind.TSX);
const awaitingFiltersText = findSoleNode(
  retroView,
  'the awaitingFilters value of the table',
  (node) => ts.isVariableDeclaration(node) && node.name.getText(retroView) === 'awaitingFilters'
).initializer.getText(retroView);

/** The count report, with the hook result and the page's setter supplied by name. */
const runReportEffect = (serverMode, serverRetro) => {
  const reported = [];
  bindLifted(liftHookCallback(RETRO_VIEW, 'useLayoutEffect', 'onTotalItemsChange'), {
    serverMode,
    serverRetro,
    awaitingFilters: bindLifted(`() => (${awaitingFiltersText})`, { serverRetro })(),
    onTotalItemsChange: (total) => reported.push(total)
  })();
  return reported;
};

/** A hook result shaped like the one RetroView reads, with the flags the caller cares about. */
const hookResult = (overrides) => ({
  items: [],
  totalItems: 0,
  totalDownloads: 0,
  totalPages: 0,
  currentPage: 1,
  pageSize: 0,
  isLoading: false,
  isFetching: false,
  hasResponse: false,
  answersFilters: true,
  error: null,
  ...overrides
});

test('the table reports nothing on the commit before its first response has arrived', () => {
  // Both flags are false here, and that is the whole trap: `isLoading` is initialized false and is
  // only set true by the fetch effect, which is a sibling of the report effect, so its update is
  // not visible on the commit the table mounts in.
  assert.deepEqual(
    runReportEffect(true, hookResult({ isLoading: false, isFetching: false, totalItems: 0 })),
    [],
    'a count reported before the first response is the placeholder zero, not a row count'
  );
});

test('the table reports the count the server answered with', () => {
  assert.deepEqual(runReportEffect(true, hookResult({ hasResponse: true, totalItems: 42 })), [42]);
});

test('a response that really is empty is reported, so the export button can read it', () => {
  assert.deepEqual(runReportEffect(true, hookResult({ hasResponse: true, totalItems: 0 })), [0]);
});

test('a table that is not showing reports nothing at all', () => {
  assert.deepEqual(runReportEffect(false, hookResult({ hasResponse: true, totalItems: 42 })), []);
});

test('a table whose last load failed reports no count, so the page adds no empty-range notice', () => {
  // The rows on screen are the last good answer's; the failed load's own box says what happened.
  assert.deepEqual(
    runReportEffect(
      true,
      hookResult({ hasResponse: true, totalItems: 0, error: new Error('down') })
    ),
    [null]
  );
});

test('an empty table that answers an earlier filter reports no count until the new answer', () => {
  const earlier = { hasResponse: true, answersFilters: false };
  assert.deepEqual(runReportEffect(true, hookResult({ ...earlier, totalItems: 0 })), [null]);
  assert.deepEqual(
    runReportEffect(true, hookResult({ ...earlier, items: [{}], totalItems: 42 })),
    [42],
    'rows that stay on screen keep their count'
  );
});

test("the empty-range notice follows the retro table's own count, not the other views' last load", () => {
  const notice = findSoleNode(
    downloadsTab,
    'the empty-range notice',
    (node) =>
      ts.isJsxExpression(node) &&
      node.expression !== undefined &&
      ts.isBinaryExpression(node.expression) &&
      node.expression.left.getText(downloadsTab).startsWith('visibleTotalItems === 0') &&
      node.expression.right.getText(downloadsTab).includes('downloads.tab.emptyRange.title')
  );
  const shows = (visibleTotalItems, serverPageError, hasNarrowingFilter = false) =>
    bindLifted(`() => (${notice.expression.left.getText(downloadsTab)})`, {
      visibleTotalItems,
      hasNarrowingFilter,
      timeRange: '24h',
      settings: { viewMode: 'retro' },
      serverPage: { error: serverPageError }
    })();

  assert.ok(shows(0, null));
  assert.ok(shows(0, new Error('down')), 'the table answered with no rows');
  assert.ok(
    !shows(null, null),
    "the table's own load failed, so the range is not known to be empty"
  );
  assert.ok(!shows(0, null, true), 'a filter emptied the table, so the range is not to blame');
});

test('an empty table says the same as the other views for the same cause', () => {
  const initializerOf = (name) =>
    findSoleNode(
      downloadsTab,
      `the ${name} value`,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(downloadsTab) === name
    ).initializer.getText(downloadsTab);
  const unfiltered = {
    hideMetadata: false,
    hideSmallFiles: false,
    hideLocalhost: false,
    hideUnknownGames: false,
    hideEvicted: false,
    hitMissFilter: 'all',
    selectedService: 'all',
    selectedClient: 'all',
    searchQuery: ''
  };
  const emptyTitle = ({ timeRange = 'live', retroEventId, ...settings }) =>
    bindLifted(`() => (${initializerOf('emptyTitle')})`, {
      hasNarrowingFilter: bindLifted(`() => (${initializerOf('hasNarrowingFilter')})`, {
        settings: { ...unfiltered, ...settings },
        retroEventId
      })(),
      timeRange,
      t: (key) => key
    })();

  assert.equal(emptyTitle({}), 'downloads.tab.emptyRecorded');
  for (const cause of [{ timeRange: '1h' }, { retroEventId: 4 }, { searchQuery: 'portal' }]) {
    assert.equal(emptyTitle(cause), 'ui.dropdown.noMatches', JSON.stringify(cause));
  }
  const drawnBy = (tag, prop) =>
    collectNodes(
      downloadsTab,
      (node) =>
        ts.isJsxSelfClosingElement(node) &&
        node.tagName.getText(downloadsTab) === tag &&
        node.attributes.getText(downloadsTab).includes(`${prop}={emptyTitle}`)
    ).length;
  assert.equal(drawnBy('RetroView', 'emptyTitle'), 1, 'the retro table');
  assert.equal(drawnBy('EmptyState', 'title'), 1, 'the other views');
});

// -- an empty answer replaces the rows alone -----------------------------------------------------

test('no answer, an empty one included, replaces the toolbar or the retro table', () => {
  // A second return would draw a page without its toolbar, and unmount the table: that aborts its
  // fetch and drops its refresh subscription, so the first download to land would never show.
  const component = findSoleNode(
    downloadsTab,
    'the DownloadsTab component',
    (node) => ts.isVariableDeclaration(node) && node.name.getText(downloadsTab) === 'DownloadsTab'
  ).initializer;
  const returns = component.body.statements.flatMap((statement) =>
    ts.isReturnStatement(statement)
      ? [statement]
      : ts.isIfStatement(statement)
        ? collectNodes(statement, ts.isReturnStatement)
        : []
  );
  assert.equal(returns.length, 1, 'the page has one return');
  const page = returns[0].getText(downloadsTab);
  assert.ok(page.includes('downloads-search-row'), 'the toolbar');
  assert.ok(page.includes('<RetroView'), 'the retro table');
});

// -- what brings the rows back once the table has stayed on screen ------------------------------

test('a refresh event while the table is showing asks it to fetch again', () => {
  const scheduled = [];
  const handlers = new Map();
  const cleanup = bindLifted(
    liftHookCallback(RETRO_HOOK, 'useEffect', 'RETRO_REFRESH_EVENTS.forEach'),
    {
      mockMode: false,
      enabled: true,
      timeRange: 'live',
      on: (name, handler) => handlers.set(name, handler),
      off: (name) => handlers.delete(name),
      reload: () => 'reload',
      scheduleReload: (fn) => scheduled.push(fn()),
      RETRO_REFRESH_EVENTS: ['DownloadCompleted'],
      RETRO_LIVE_ONLY_EVENTS: ['DownloadsRefresh']
    }
  )();

  handlers.get('DownloadCompleted')();
  handlers.get('DownloadsRefresh')();

  assert.deepEqual(scheduled, ['reload', 'reload'], 'a landed download has to refetch the table');

  cleanup();
  assert.equal(handlers.size, 0, 'every handler the effect added has to be taken off again');
});

// -- the busy indicator ------------------------------------------------------------------------

test('switching the fetch off clears the busy flags it left behind', () => {
  const calls = { setIsFetching: [], setIsLoading: [] };
  const requestInFlightRef = { current: true };
  const reloadPendingRef = { current: true };
  const followUpWantedRef = { current: true };
  const cleanup = bindLifted(
    liftHookCallback(RETRO_HOOK, 'useEffect', 'ApiService.getRetroDownloads'),
    {
      refreshVersion: 0,
      prevRefreshVersionRef: { current: 0 },
      enabled: false,
      requestInFlightRef,
      reloadPendingRef,
      followUpWantedRef,
      setIsFetching: (value) => calls.setIsFetching.push(value),
      setIsLoading: (value) => calls.setIsLoading.push(value),
      setIsRequesting: () => undefined
    }
  )();

  // The settle skips an aborted request on purpose, so nothing else can turn these off: the
  // request that was in flight when the view switched away is aborted by the cleanup and its
  // `finally` returns early. Left set, the spinner beside the search box never stops.
  assert.deepEqual(calls.setIsFetching, [false]);
  assert.deepEqual(calls.setIsLoading, [false]);
  assert.equal(requestInFlightRef.current, false);
  assert.equal(reloadPendingRef.current, false);
  assert.equal(followUpWantedRef.current, false);
  assert.equal(cleanup, undefined, 'no request started, so there is nothing to abort');
});

// -- an answer with no rows in it is still an answer --------------------------------------------

const retroHook = parseSource(RETRO_HOOK);

const hasResponseText = findSoleNode(
  retroHook,
  'the hasResponse the hook returns',
  (node) => ts.isPropertyAssignment(node) && node.name.getText(retroHook) === 'hasResponse'
).initializer.getText(retroHook);

test('a response holding no rows still counts as a response', () => {
  const hasResponse = (data) => bindLifted(`() => (${hasResponseText})`, { data })();

  assert.equal(hasResponse(null), false, 'nothing has answered yet');
  assert.equal(
    hasResponse({ items: [], totalItems: 0, totalDownloads: 0, totalPages: 0 }),
    true,
    'an empty table is an answer; without this the count is never reported and the notice sticks'
  );
});

test('the hook stores the empty answer it was given rather than dropping it', async () => {
  const calls = { setData: [], setError: [], setIsFetching: [], setIsLoading: [] };
  const empty = {
    items: [],
    totalItems: 0,
    totalDownloads: 0,
    totalPages: 0,
    currentPage: 1,
    pageSize: 20
  };
  bindLifted(liftHookCallback(RETRO_HOOK, 'useEffect', 'ApiService.getRetroDownloads'), {
    refreshVersion: 0,
    prevRefreshVersionRef: { current: 0 },
    enabled: true,
    page: 1,
    pageSize: 20,
    sort: 'recent',
    service: 'all',
    client: 'all',
    search: '',
    hideLocalhost: false,
    hideMetadata: false,
    hideSmallFiles: false,
    hideEvicted: false,
    hideUnknown: false,
    includeActive: undefined,
    hitMiss: 'all',
    groupByGame: false,
    groupByService: false,
    mergeAcrossServices: undefined,
    groupUnknownGames: undefined,
    groupByFrequency: undefined,
    startTime: undefined,
    endTime: undefined,
    eventId: undefined,
    mockMode: false,
    MockDataService: {
      generateMockRetroData: () => {
        throw new Error('the toggle is off, so the generator must not be reached');
      }
    },
    ApiService: { getRetroDownloads: () => Promise.resolve(empty) },
    ApiError: class ApiError extends Error {},
    ALL_ITEMS_PAGE_SIZE: null,
    fetchEveryPage: () => {
      throw new Error('a numbered page size must not take the All walk');
    },
    EMPTY_RESPONSE: empty,
    hasInitialDataRef: { current: false },
    requestInFlightRef: { current: false },
    reloadPendingRef: { current: false },
    followUpWantedRef: { current: false },
    setRefreshVersion: () => undefined,
    requestedFilters: '',
    setAnsweredFilters: () => undefined,
    setData: (value) => calls.setData.push(value),
    setError: (value) => calls.setError.push(value),
    setIsFetching: (value) => calls.setIsFetching.push(value),
    setIsLoading: (value) => calls.setIsLoading.push(value),
    setIsRequesting: () => undefined
  })();

  await Promise.resolve();
  await Promise.resolve();

  assert.deepEqual(
    calls.setData,
    [empty],
    'the empty page has to reach state to count as an answer'
  );
  assert.deepEqual(calls.setError, [null], 'an empty page is not an error');
});
