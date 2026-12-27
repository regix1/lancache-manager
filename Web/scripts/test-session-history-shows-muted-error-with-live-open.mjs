import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import ts from 'typescript';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { prefillSessionAnswers } from './prefill-page.mjs';
import { managementCard, openTab, waitFor } from './tab-page.mjs';
import {
  browserTest,
  findSoleNode,
  parseSource,
  server,
  settle,
  translator,
  transpile
} from './transpile-module.mjs';

const SESSIONS_PATH = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
const SESSIONS = 'management.prefillSessions';
const t = translator('en');

const emptyHistoryBranch = () => {
  const sourceFile = parseSource(SESSIONS_PATH, ts.ScriptKind.TSX);
  const node = findSoleNode(
    sourceFile,
    'empty Session History sessionsError branch',
    (candidate) =>
      ts.isConditionalExpression(candidate) &&
      candidate.condition.getText(sourceFile) === 'sessionsError' &&
      candidate.whenTrue.getText(sourceFile).includes('historyErrorBlock')
  );
  return node.whenTrue.getText(sourceFile);
};

test('empty Session History stays quiet while the connection banner is up', () => {
  const compiled = transpile(
    `const renderBranch = () => (${emptyHistoryBranch()});`,
    ts.ModuleKind.CommonJS,
    { jsx: ts.JsxEmit.React }
  );
  const errorBox = React.createElement('div', { 'data-box': 'error' });
  const EmptyState = () => null;
  const evalBranch = (liveSessionsExpanded, connectionLost) =>
    new Function(
      'React',
      'historyErrorBlock',
      'connectionLost',
      'EmptyState',
      't',
      `${compiled}\nreturn renderBranch();`
    )(React, liveSessionsExpanded ? false : errorBox, connectionLost, EmptyState, (key) => key);

  assert.equal(evalBranch(false, false), errorBox);
  const openConnected = evalBranch(true, false);
  assert.ok(React.isValidElement(openConnected));
  assert.equal(openConnected.type, EmptyState);
  assert.deepEqual(openConnected.props, {
    variant: 'text',
    title: `${SESSIONS}.errors.loadHistory`
  });
  assert.equal(
    evalBranch(true, true),
    false,
    'while the connection banner is up Session History stays quiet instead of drawing a muted failure sentence'
  );
});

browserTest(
  'a failed sessions read with both sections open shows one error box and the muted sentence in Session History',
  async (browser) => {
    const read = deferred();
    let asked = 0;
    const base = server(prefillSessionAnswers());
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { 'management-active-section': 'prefill-sessions' },
      tab: 'management',
      shown: '.management-nav-container',
      route: async (request) => {
        if (new URL(request.request().url()).pathname !== '/api/prefill-admin/sessions') {
          return base(request);
        }
        asked += 1;
        await read.promise;
        return request.fulfill({ status: 500, json: {} });
      }
    });

    try {
      await waitFor(() => asked > 0, '/api/prefill-admin/sessions was never requested');
      await page.evaluate(settle);
      const historyCard = managementCard(page, `${SESSIONS}.sessionHistory`);
      const liveCard = managementCard(page, `${SESSIONS}.liveSessions`);
      const loadingHeight = (await historyCard.boundingBox()).height;

      read.resolve();
      await liveCard.locator('.alert', { hasText: t(`${SESSIONS}.errors.loadSessions`) }).waitFor();
      await page.evaluate(settle);

      assert.equal(
        await page.locator('.alert', { hasText: t(`${SESSIONS}.errors.loadHistory`) }).count(),
        0,
        'only Live Sessions shows an error box while it is open'
      );
      assert.equal(
        await historyCard.getByText(t(`${SESSIONS}.errors.loadHistory`), { exact: true }).count(),
        1,
        'Session History shows its muted failure sentence instead of an empty card'
      );
      const failedHeight = (await historyCard.boundingBox()).height;
      assert.ok(
        Math.abs(failedHeight - loadingHeight) <= SLACK_PX,
        `Session History height moved from ${loadingHeight} px while loading to ${failedHeight} px after failure`
      );
    } finally {
      await context.close();
    }
  }
);
