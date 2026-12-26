import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import typescript from 'typescript';
import {
  bindLifted,
  findSoleNode,
  liftHookCallback,
  parseSource,
  translator
} from './transpile-module.mjs';

/**
 * The domain source footer shows the last refresh failure. A new refresh keeps that line on screen
 * while its request runs, and only the request's answer changes it: a failure replaces it, a
 * success removes it. The Refresh handler is lifted from the shipped file and driven step by step.
 */

const SECTION = 'src/components/features/management/status-check/StatusCheckSection.tsx';

test('the refresh failure line changes only when a refresh answers', async () => {
  const page = {
    refreshError: { text: 'earlier failure', unanswered: null },
    refreshing: false,
    reloaded: 0
  };
  const answers = [];
  const handleRefreshDomains = bindLifted(
    liftHookCallback(SECTION, 'useCallback', 'refreshCacheDomains'),
    {
      setRefreshingDomains: (value) => {
        page.refreshing = value;
      },
      setRefreshError: (value) => {
        page.refreshError = value;
      },
      ApiService: {
        refreshCacheDomains: () =>
          new Promise((resolve, reject) => {
            answers.push({ resolve, reject });
          })
      },
      reloadDomains: async () => {
        page.reloaded += 1;
      },
      fetchedAtUtc: null,
      isUnansweredError: () => false,
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message
    }
  );

  const failing = handleRefreshDomains();
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(page.refreshing, true);
  assert.equal(
    page.refreshError.text,
    'earlier failure',
    'the click leaves the failure line in place'
  );
  answers[0].reject(new Error('resolver unreachable'));
  await failing;
  assert.equal(
    page.refreshError.text,
    'resolver unreachable',
    'a new failure replaces the old one'
  );
  assert.equal(page.refreshing, false);

  const succeeding = handleRefreshDomains();
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(
    page.refreshError.text,
    'resolver unreachable',
    'the retry click leaves it in place'
  );
  answers[1].resolve({ domainsSource: 'uklans' });
  await succeeding;
  assert.equal(page.refreshError, null, 'a successful refresh removes the failure line');
  assert.equal(page.reloaded, 1);
  assert.equal(page.refreshing, false);
});

test('a list reload that fails after a refresh that worked shows its own line', async () => {
  const page = {
    refreshError: null,
    reloadError: null,
    refreshing: false,
    domainGroups: ['steam'],
    status: { domainsSource: 'old' }
  };
  let listAnswer = () => Promise.reject(new Error('list read failed'));
  const reloadDomains = bindLifted(liftHookCallback(SECTION, 'useCallback', 'getCacheDomains()'), {
    statusVersionRef: { current: 0 },
    domainsRequestRef: { current: 0 },
    domainsShownRef: { current: 0 },
    setStatus: (update) => {
      page.status = update(page.status);
    },
    setDomainGroups: (value) => {
      page.domainGroups = value;
    },
    setReloadError: (value) => {
      page.reloadError = value;
    },
    ApiService: { getCacheDomains: () => listAnswer() },
    getErrorMessage: (error) => error.message
  });
  const handleRefreshDomains = bindLifted(
    liftHookCallback(SECTION, 'useCallback', 'refreshCacheDomains'),
    {
      setRefreshingDomains: (value) => {
        page.refreshing = value;
      },
      setRefreshError: (value) => {
        page.refreshError = value;
      },
      ApiService: { refreshCacheDomains: async () => ({ domainsSource: 'uklans' }) },
      reloadDomains,
      fetchedAtUtc: null,
      isUnansweredError: () => false,
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message
    }
  );

  await handleRefreshDomains();
  assert.equal(page.refreshError, null, 'the refresh worked, so no refresh failure is shown');
  assert.equal(page.reloadError, 'list read failed', 'the reload failure is shown as its own');
  assert.deepEqual(page.domainGroups, ['steam'], 'the earlier list stays on screen');
  assert.deepEqual(page.status, { domainsSource: 'old' });
  assert.equal(page.refreshing, false);

  // The push sent after a refresh reloads the list again; a read that works clears the line.
  listAnswer = async () => ({ services: ['steam', 'epic'], domainsSource: 'uklans' });
  await reloadDomains();
  assert.equal(page.reloadError, null);
  assert.deepEqual(page.domainGroups, ['steam', 'epic']);
  assert.deepEqual(page.status, { domainsSource: 'uklans' });

  // A reconnect read that loads the list makes the shown list current, so the line goes too.
  page.reloadError = 'list read failed';
  const loadAll = bindLifted(liftHookCallback(SECTION, 'useCallback', 'getCacheDomains(signal)'), {
    mockMode: false,
    ApiService: {
      getStatusCheck: async () => Promise.reject(new Error('status read failed')),
      getCacheDomains: async () => ({ services: ['steam'] })
    },
    finishedOperationIdsRef: { current: new Set() },
    currentOperationRef: { current: null },
    statusVersionRef: { current: 0 },
    domainsRequestRef: { current: 0 },
    domainsShownRef: { current: 0 },
    savedModeRef: { current: { mode: 'auto' } },
    savingModeRef: { current: null },
    keepPickedMode: (current) => current,
    setStatus: () => undefined,
    setIsRunning: () => undefined,
    setStatusError: () => undefined,
    setDomainGroups: (value) => {
      page.domainGroups = value;
    },
    setReloadError: (value) => {
      page.reloadError = value;
    },
    setIsLoading: () => undefined,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message
  });
  await loadAll();
  assert.equal(page.reloadError, null);
  assert.deepEqual(page.domainGroups, ['steam']);
});

test('the footer names a failed list reload apart from a failed refresh', () => {
  const footer = parseSource(
    'src/components/features/management/status-check/DomainSourceFooter.tsx',
    typescript.ScriptKind.TSX
  );
  const arrow = findSoleNode(
    footer,
    'DomainSourceFooter declaration',
    (node) =>
      typescript.isVariableDeclaration(node) && node.name.getText(footer) === 'DomainSourceFooter'
  ).initializer.getText(footer);
  const DomainSourceFooter = bindLifted(
    arrow,
    {
      React,
      useTranslation: () => ({ t: translator('en') }),
      useMockMode: () => ({ mockMode: false }),
      DisabledActionGate: ({ children }) => children,
      Button: ({ children }) => React.createElement('button', null, children),
      formatRelativeTime: () => 'now',
      formatRepoShortName: () => 'repo'
    },
    { jsx: typescript.JsxEmit.React }
  );
  const render = (props) =>
    renderToStaticMarkup(
      React.createElement(DomainSourceFooter, {
        source: null,
        onRefresh: () => undefined,
        refreshing: false,
        refreshError: null,
        reloadError: null,
        ...props
      })
    );

  const reloadFailed = render({ reloadError: 'list read failed' });
  assert.match(reloadFailed, /The domain list could not be reloaded: list read failed/);
  assert.doesNotMatch(reloadFailed, /Refresh failed/);
  assert.doesNotMatch(render({}), /could not be reloaded/);
  assert.match(reloadFailed, /<p [^>]*role="alert"[^>]*>The domain list could not be reloaded/);
  assert.match(
    render({ refreshError: 'resolver unreachable' }),
    /<p [^>]*role="alert"[^>]*>Refresh failed: resolver unreachable/
  );
  assert.match(
    render({ refreshError: 'no answer came', refreshUnanswered: true }),
    /<p [^>]*role="alert"[^>]*>no answer came/
  );
  assert.doesNotMatch(render({}), /role="alert"/);

  const unknownSource = render({
    source: {
      repoUrl: '',
      branch: '',
      envFilePath: null,
      envSource: 'defaults',
      noFetch: true,
      fetchedAtUtc: '2026-11-10T09:00:00Z',
      fromCache: true,
      error: null
    }
  });
  assert.match(unknownSource, /Domain list from an unknown source/);
  assert.doesNotMatch(unknownSource, /Domain list from @/);
});

test('the footer renders the domain source stage key in en and zh, and hides without a key or during refresh errors', () => {
  const footer = parseSource(
    'src/components/features/management/status-check/DomainSourceFooter.tsx',
    typescript.ScriptKind.TSX
  );
  const arrow = findSoleNode(
    footer,
    'DomainSourceFooter declaration',
    (node) =>
      typescript.isVariableDeclaration(node) && node.name.getText(footer) === 'DomainSourceFooter'
  ).initializer.getText(footer);
  const renderIn = (locale, props) => {
    const DomainSourceFooter = bindLifted(
      arrow,
      {
        React,
        useTranslation: () => ({ t: translator(locale) }),
        useMockMode: () => ({ mockMode: false }),
        DisabledActionGate: ({ children }) => children,
        Button: ({ children }) => React.createElement('button', null, children),
        formatRelativeTime: () => 'now',
        formatRepoShortName: () => 'repo'
      },
      { jsx: typescript.JsxEmit.React }
    );
    return renderToStaticMarkup(
      React.createElement(DomainSourceFooter, {
        source: null,
        onRefresh: () => undefined,
        refreshing: false,
        refreshError: null,
        reloadError: null,
        ...props
      })
    );
  };
  const baseSource = {
    repoUrl: 'https://github.com/uklans/cache-domains.git',
    branch: 'master',
    envFilePath: null,
    envSource: 'defaults',
    noFetch: false,
    fetchedAtUtc: '2026-11-10T09:00:00Z',
    fromCache: true
  };

  for (const locale of ['en', 'zh']) {
    const t = translator(locale);
    const unreachable = renderIn(locale, {
      source: {
        ...baseSource,
        error: 'English fallback unreachable',
        stageKey: 'errors.http.hostUnreachable',
        context: { host: 'codeload.github.com' }
      }
    }).replaceAll('&#x27;', "'");
    assert.ok(
      unreachable.includes(
        t('management.sections.statusCheck.footerError', {
          error: t('errors.http.hostUnreachable', { host: 'codeload.github.com' })
        })
      ),
      `${locale}: expected localized hostUnreachable message, got: ${unreachable}`
    );
    assert.doesNotMatch(unreachable, /English fallback unreachable/);
    assert.match(unreachable, /<p [^>]*role="alert"/);

    for (const [stageKey, fallback] of [
      ['errors.statusCheck.domainsNotSaved', 'English NOFETCH fallback'],
      ['errors.statusCheck.domainsDownloadFailed', 'English download fallback']
    ]) {
      const html = renderIn(locale, {
        source: {
          ...baseSource,
          error: fallback,
          stageKey,
          context: null
        }
      });
      assert.ok(
        html.includes(t('management.sections.statusCheck.footerError', { error: t(stageKey) })),
        `${locale}: expected localized ${stageKey} message, got: ${html}`
      );
      assert.ok(!html.includes(fallback), `${locale}: leaked English fallback for ${stageKey}`);
    }
  }

  const withoutKey = renderIn('en', {
    source: {
      ...baseSource,
      error: 'Legacy English error without stage key',
      stageKey: null,
      context: null
    }
  });
  assert.doesNotMatch(withoutKey, /Domain list problem/);
  assert.doesNotMatch(withoutKey, /Legacy English error without stage key/);

  const maskedByRefreshError = renderIn('en', {
    refreshError: 'NOFETCH is enabled',
    source: {
      ...baseSource,
      error: 'English fallback unreachable',
      stageKey: 'errors.http.hostUnreachable',
      context: { host: 'github.com' }
    }
  });
  assert.match(maskedByRefreshError, /Refresh failed: NOFETCH is enabled/);
  assert.doesNotMatch(maskedByRefreshError, /Domain list problem/);
  assert.doesNotMatch(maskedByRefreshError, /could not reach github\.com/);
});

test('overlapping domain-list reads keep the newer result or error in all eight orders', async () => {
  const deferredRead = () => {
    let resolve;
    let reject;
    const promise = new Promise((res, rej) => {
      resolve = res;
      reject = rej;
    });
    return { promise, resolve, reject };
  };
  const makeHarness = () => {
    const page = {
      domains: ['initial'],
      status: { domainsSource: 'initial' },
      reloadError: null,
      loadCalls: 0
    };
    const statusVersionRef = { current: 0 };
    const domainsRequestRef = { current: 0 };
    const domainsShownRef = { current: 0 };
    const reads = [];
    const ApiService = {
      getStatusCheck: async () => ({ isRunning: false, operationId: null }),
      getCacheDomains: () => {
        const read = deferredRead();
        reads.push(read);
        return read.promise;
      }
    };
    const reloadDomains = bindLifted(
      liftHookCallback(SECTION, 'useCallback', 'getCacheDomains()'),
      {
        statusVersionRef,
        domainsRequestRef,
        domainsShownRef,
        ApiService,
        setDomainGroups: (value) => {
          page.domains = value;
        },
        setStatus: (update) => {
          page.status = typeof update === 'function' ? update(page.status) : update;
        },
        setReloadError: (value) => {
          page.reloadError = value;
        },
        getErrorMessage: (error) => error.message
      }
    );
    let loadAll;
    loadAll = bindLifted(liftHookCallback(SECTION, 'useCallback', 'getCacheDomains(signal)'), {
      mockMode: false,
      statusVersionRef,
      domainsRequestRef,
      domainsShownRef,
      savedModeRef: { current: { mode: 'auto' } },
      savingModeRef: { current: null },
      keepPickedMode: (current) => current,
      ApiService,
      finishedOperationIdsRef: { current: new Set() },
      currentOperationRef: { current: null },
      loadAll: (signal) => loadAll(signal),
      setStatus: (update) => {
        page.status = typeof update === 'function' ? update(page.status) : update;
      },
      setIsRunning: () => undefined,
      setStatusError: () => undefined,
      setDomainGroups: (value) => {
        page.domains = value;
      },
      setReloadError: (value) => {
        page.reloadError = value;
      },
      setIsLoading: () => undefined,
      clearCancel: () => undefined,
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    });
    const run = (kind) => {
      if (kind === 'L') page.loadCalls += 1;
      return kind === 'R' ? reloadDomains() : loadAll();
    };
    return { page, reads, run };
  };
  const flush = () => new Promise((resolve) => setImmediate(resolve));
  const okList = (name) => ({ services: [name], domainsSource: name });

  const cases = [
    {
      name: 'R1, L2; L2 answers first, R1 last',
      order: ['R', 'L'],
      settle: [
        [1, 'ok', 'list-2'],
        [0, 'ok', 'list-1']
      ],
      domains: ['list-2'],
      error: null
    },
    {
      name: 'R1, L2; L2 first, R1 fails last',
      order: ['R', 'L'],
      settle: [
        [1, 'ok', 'list-2'],
        [0, 'err', 'err-1']
      ],
      domains: ['list-2'],
      error: null
    },
    {
      name: 'L1, R2; L1 first, R2 last',
      order: ['L', 'R'],
      settle: [
        [0, 'ok', 'list-1'],
        [1, 'ok', 'list-2']
      ],
      domains: ['list-2'],
      error: null
    },
    {
      name: 'L1, R2; R2 first, L1 last (loadAll asks again)',
      order: ['L', 'R'],
      settle: [
        [1, 'ok', 'list-2'],
        [0, 'ok', 'list-1']
      ],
      third: 'list-3',
      domains: ['list-3'],
      error: null
    },
    {
      name: 'L1, R2; R2 fails first, L1 last',
      order: ['L', 'R'],
      settle: [
        [1, 'err', 'err-2'],
        [0, 'ok', 'list-1']
      ],
      domains: ['initial'],
      error: 'err-2'
    },
    {
      name: 'R1, L2; L2 fails first, R1 last',
      order: ['R', 'L'],
      settle: [
        [1, 'err', 'err-2'],
        [0, 'ok', 'list-1']
      ],
      domains: ['list-1'],
      error: null
    },
    {
      name: 'R1, R2; R2 first, R1 last',
      order: ['R', 'R'],
      settle: [
        [1, 'ok', 'list-2'],
        [0, 'ok', 'list-1']
      ],
      domains: ['list-2'],
      error: null
    },
    {
      name: 'R1, R2; R2 first, R1 fails last',
      order: ['R', 'R'],
      settle: [
        [1, 'ok', 'list-2'],
        [0, 'err', 'err-1']
      ],
      domains: ['list-2'],
      error: null
    }
  ];

  for (const item of cases) {
    const h = makeHarness();
    const first = h.run(item.order[0]);
    const second = h.run(item.order[1]);
    await flush();
    const [s0, s1] = item.settle;
    if (s0[1] === 'ok') h.reads[s0[0]].resolve(okList(s0[2]));
    else h.reads[s0[0]].reject(new Error(s0[2]));
    await flush();
    if (s1[1] === 'ok') h.reads[s1[0]].resolve(okList(s1[2]));
    else h.reads[s1[0]].reject(new Error(s1[2]));
    await flush();
    if (item.third) {
      assert.equal(h.reads.length, 3, `${item.name}: loadAll should read again`);
      h.reads[2].resolve(okList(item.third));
    }
    await Promise.all([first, second]);
    assert.deepEqual(h.page.domains, item.domains, `${item.name}: domains`);
    assert.equal(h.page.reloadError, item.error, `${item.name}: reloadError`);
  }
});
