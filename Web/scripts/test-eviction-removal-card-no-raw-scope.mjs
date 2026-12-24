import assert from 'node:assert/strict';
import test from 'node:test';
import { readApi, serverSends } from './live-refetch-harness.mjs';
import {
  appTranslator,
  compileTree,
  loadNotificationModules,
  moduleUrl
} from './transpile-module.mjs';

/**
 * Eviction removal cards for a service scope or for a game without a stored name must not print
 * the raw scope word ("Service", "service", "Steam", "steam", "Epic", "epic", "Named", "named")
 * in either English or Chinese, and the live start message must match the message shown after a
 * reload.
 */

globalThis.evictionScopeTranslator = appTranslator;
const modules = await loadNotificationModules(
  moduleUrl('export default globalThis.evictionScopeTranslator;')
);
const { createRecoveryRunner } = modules;
const eviction = modules.NOTIFICATION_REGISTRY.find(
  (candidate) => candidate.type === 'eviction_removal'
);
assert.ok(eviction, 'eviction_removal missing from NOTIFICATION_REGISTRY');

const { formatServiceLabel } = await import(
  await compileTree('../src/utils/serviceDisplayName.ts')
);

const CASES = [
  {
    scope: 'Service',
    key: 'wsus',
    serviceLabel: formatServiceLabel('wsus'),
    forbidden: /\bservice\b/i
  },
  {
    scope: 'Service',
    key: 'epicgames',
    serviceLabel: formatServiceLabel('epicgames'),
    forbidden: /\bservice\b/i
  },
  {
    scope: 'Service',
    key: 'xboxlive',
    serviceLabel: formatServiceLabel('xboxlive'),
    forbidden: /\bservice\b/i
  },
  {
    scope: 'Steam',
    key: '730',
    resolvedGameAppId: '730',
    forbidden: /\bsteam\b/i
  },
  {
    scope: 'Epic',
    key: 'fn9d1',
    resolvedEpicAppId: 'fn9d1',
    forbidden: /\bepic\b/i
  },
  {
    scope: 'Named',
    key: 'blizzard',
    namedGameKey: 'wow',
    forbidden: /\bnamed\b/i
  }
];

const parseDictionary = (expression, values) => {
  if (!/^new\s+Dictionary\s*</.test(expression)) return undefined;
  const open = expression.indexOf('{');
  const close = expression.lastIndexOf('}');
  if (open < 0 || close < open) return undefined;
  const pairs = {};
  const entries = expression.slice(open + 1, close).matchAll(/\["([^"]+)"\]\s*=\s*([^,}]+)/g);
  for (const [, name, raw] of entries) {
    const trimmed = raw.trim();
    if (trimmed === 'scope.ToString()') pairs[name] = values.scope;
    else if (trimmed === 'key') pairs[name] = values.key;
    else if (trimmed.startsWith('"') && trimmed.endsWith('"')) pairs[name] = JSON.parse(trimmed);
    else pairs[name] = trimmed;
  }
  return pairs;
};

const readStartStageKey = (expression, scope) => {
  const call = /^(\w+)\s*\(\s*scope\s*\)$/.exec(expression);
  if (!call) return undefined;
  const source = readApi('Core/Services/Cache/CacheReconciliationService.cs');
  const declaration = new RegExp(
    `\\b${call[1]}\\s*\\(\\s*EvictionScope\\s+(\\w+)\\s*\\)\\s*=>\\s*([^;]+);`
  ).exec(source);
  assert.ok(
    declaration,
    `no expression-bodied helper ${call[1]}(EvictionScope) in CacheReconciliationService.cs`
  );
  const [, parameter, body] = declaration;
  const ternary = new RegExp(
    `^${parameter}\\s*==\\s*EvictionScope\\.(\\w+)\\s*\\?\\s*("[^"]+")\\s*:\\s*("[^"]+")$`
  ).exec(body.trim());
  assert.ok(ternary, `cannot read stage key branch from ${call[1]}: ${body.trim()}`);
  return scope === ternary[1] ? JSON.parse(ternary[2]) : JSON.parse(ternary[3]);
};

const liveEventFor = (entry) => {
  const sent = serverSends(
    'Core/Services/Cache/CacheReconciliationService.cs',
    'StartScopedEvictionRemovalAsync',
    (expression) => {
      if (expression === 'operationId') return 'ev-live';
      if (expression === 'resolvedGameName') return null;
      if (expression === 'resolvedGameAppId') return entry.resolvedGameAppId ?? null;
      if (expression === 'resolvedEpicAppId') return entry.resolvedEpicAppId ?? null;
      if (expression === 'scope == EvictionScope.Named ? namedGameKey : null') {
        return entry.scope === 'Named' ? (entry.namedGameKey ?? null) : null;
      }
      const stageKey = readStartStageKey(expression, entry.scope);
      if (stageKey !== undefined) return stageKey;
      return parseDictionary(expression, entry);
    }
  );
  const started = sent.find(([name]) => name === 'EvictionRemovalStarted');
  assert.ok(started, 'StartScopedEvictionRemovalAsync must send EvictionRemovalStarted');
  assert.equal(
    typeof started[1].stageKey,
    'string',
    `expected a string stageKey from StartScopedEvictionRemovalAsync, got ${String(started[1].stageKey)}`
  );
  return started[1];
};

const recoveredMessageFor = async (entry) => {
  const messages = [];
  const recover = createRecoveryRunner(async () => ({
    ok: true,
    status: 200,
    json: async () => ({
      isProcessing: true,
      evictionRemovals: [
        {
          operationId: 'ev-rec',
          scope: entry.scope.toLowerCase(),
          key: entry.key,
          ...(entry.namedGameKey !== undefined && { gameKey: entry.namedGameKey })
        }
      ]
    })
  }));
  await recover(new Set(['eviction_removal']), (_type, _id, detail) => {
    messages.push(detail.message);
  });
  assert.equal(
    messages.length,
    1,
    `expected one recovered message for ${entry.scope}:${entry.key}`
  );
  return messages[0];
};

test('eviction removal cards omit the raw scope word in en and zh and match across reload', async () => {
  const problems = [];
  try {
    for (const language of ['en', 'zh']) {
      await appTranslator.changeLanguage(language);
      for (const entry of CASES) {
        const liveMessage = eviction.started.getMessage(liveEventFor(entry));
        const recoveredMessage = await recoveredMessageFor(entry);
        const expectedTarget = entry.serviceLabel ?? entry.key;

        for (const [kind, text] of [
          ['live', liveMessage],
          ['recovered', recoveredMessage]
        ]) {
          if (entry.forbidden.test(text)) {
            problems.push(
              `${language} ${entry.scope}:${entry.key} ${kind} printed raw scope: "${text}"`
            );
          }
          if (!text.includes(expectedTarget)) {
            problems.push(
              `${language} ${entry.scope}:${entry.key} ${kind} missing "${expectedTarget}": "${text}"`
            );
          }
          if (/\{\{\w+\}\}/.test(text)) {
            problems.push(
              `${language} ${entry.scope}:${entry.key} ${kind} left placeholder: "${text}"`
            );
          }
        }
        if (liveMessage !== recoveredMessage) {
          problems.push(
            `${language} ${entry.scope}:${entry.key} changed after reload: "${liveMessage}" vs "${recoveredMessage}"`
          );
        }
      }
    }
  } finally {
    await appTranslator.changeLanguage('en');
  }

  assert.deepEqual(problems, [], problems.join('\n'));
});
