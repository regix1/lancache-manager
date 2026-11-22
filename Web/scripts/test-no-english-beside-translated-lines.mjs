import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { normalizePath, repository, sourceFiles } from './source-contracts.mjs';
import { appTranslator, collectNodes, make, parseSource } from './transpile-module.mjs';

/**
 * A line the app draws through a translation key is drawn in the reader's language, or the locale
 * check fails on the missing key. English written beside the key (an i18next `defaultValue`, or an
 * English name put into the line) is what a Chinese reader sees whenever that key or value is
 * missing, and it hides the missing key from the locale check.
 */

const XBOX_STATUS = 'src/components/features/management/xbox/XboxDaemonStatus.tsx';

/** Every `t(...)` call in the shipped Web sources that hands i18next an options object. */
const translatedCalls = () => {
  const webRoot = `${normalizePath(path.join(repository, 'Web'))}/`;
  return sourceFiles()
    .map(({ file, text }) => ({ file: normalizePath(file), text }))
    .filter(({ file }) => file.startsWith(`${webRoot}src/`) && /\.tsx?$/.test(file))
    .filter(({ text }) => text.includes('t('))
    .flatMap(({ file }) => {
      const relative = file.slice(webRoot.length);
      const source = parseSource(relative);
      return collectNodes(
        source,
        (node) =>
          typescript.isCallExpression(node) &&
          node.expression.getText(source) === 't' &&
          node.arguments.length > 1 &&
          typescript.isObjectLiteralExpression(node.arguments[1])
      ).map((call) => ({
        where: `${relative}:${source.getLineAndCharacterOfPosition(call.getStart(source)).line + 1}`,
        key: call.arguments[0].getText(source),
        fallback: call.arguments[1].properties.find(
          (property) => property.name?.getText(source) === 'defaultValue'
        ),
        source
      }));
    });
};

test('no translated line carries text a reader sees when its key is missing', () => {
  const calls = translatedCalls();
  assert.ok(calls.length > 0, 'no t() call with options was found in Web/src');
  const fallbacks = calls
    .filter((call) => call.fallback !== undefined)
    .map(
      (call) =>
        `${call.where} t(${call.key}) draws ${call.fallback.initializer.getText(call.source)} ` +
        'when the key is missing'
    );
  assert.deepEqual(fallbacks, [], 'translated lines carry a fallback text beside their key');
});

test('the Xbox card of an account with no display name draws its line in Chinese', () => {
  const { hooks, draw } = hookStore();
  const chinese = appTranslator.getFixedT('zh');
  const Status = make(
    XBOX_STATUS,
    'XboxDaemonStatus',
    withStubs(XBOX_STATUS, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: chinese }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      getIntegrationReasonKey: (reason) => `integrations.reasons.${reason}`,
      useXboxMappingAuth: () => ({
        state: { attemptId: null },
        actions: {},
        startLogin: () => undefined,
        cancelLogin: () => undefined,
        // Signed in, but Microsoft sent no gamertag.
        authStatus: {
          canManage: true,
          isAuthenticated: true,
          displayName: null,
          canSignIn: false,
          canRecover: false,
          canLogout: true,
          ownershipReason: null,
          expiresAtUtc: null
        },
        refreshStatus: () => undefined,
        statusLoading: false,
        statusError: null,
        loginDeadline: null,
        identity: 'admin'
      })
    })
  );
  const tree = draw(() => Status({ authMode: 'authenticated', mockMode: false }));
  const card = elementsIn(tree).find((element) => typeof element.props.headline === 'string');
  assert.notEqual(card, undefined, 'the Xbox card draws no headline');
  // The brand name stays as it is in Chinese; any other English word is a fallback.
  const english = card.props.headline.match(/\b(?!Xbox\b)[A-Za-z]{3,}\b/g) ?? [];
  assert.deepEqual(
    english,
    [],
    `the Chinese Xbox card reads ${JSON.stringify(card.props.headline)} for an account with no display name`
  );
});
